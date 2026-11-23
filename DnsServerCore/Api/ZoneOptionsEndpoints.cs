#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using DnsServerCore.Auth;
using DnsServerCore.Dns;
using DnsServerCore.Dns.Zones;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using TechnitiumLibrary.Net;
using TechnitiumLibrary.Net.Dns;
using TechnitiumLibrary.Net.Dns.ResourceRecords;

namespace DnsServerCore.Api;

/// <param name="Mode">nobody, anyone, privateNetworks, zoneNameServers, listed, or zoneNameServersAndListed.</param>
internal sealed record ZoneQueryAccessOptions(string Mode, IReadOnlyList<string> Networks);

/// <param name="Mode">nobody, anyone, zoneNameServers, listed, or zoneNameServersAndListed.</param>
/// <param name="TsigKeys">Keys a transfer must be signed with; empty when any or none will do.</param>
internal sealed record ZoneTransferOptions(string Mode, IReadOnlyList<string> Networks, IReadOnlyList<string> TsigKeys);

/// <param name="Mode">off, zoneNameServers, listed, or zoneNameServersAndListed.</param>
internal sealed record ZoneNotifyOptions(string Mode, IReadOnlyList<string> Servers);

/// <param name="Names">Names in the zone, or <c>*.</c> and a name for the names below it.</param>
/// <param name="Types">Record types, or ANY.</param>
internal sealed record ZoneUpdatePolicy(string TsigKey, IReadOnlyList<string> Names, IReadOnlyList<string> Types);

/// <param name="Mode">nobody, anyone, zoneNameServers, listed, or zoneNameServersAndListed.</param>
/// <param name="Policies">
/// With any policy, an update must also be signed with a policy's key and touch only its names and types. Null for
/// secondary zones, which pass updates on to their primary.
/// </param>
internal sealed record ZoneUpdateOptions(
    string Mode,
    IReadOnlyList<string> Networks,
    IReadOnlyList<ZoneUpdatePolicy>? Policies
);

/// <param name="Servers">Empty to find the primary servers by NS lookup.</param>
/// <param name="TransferProtocol">Secondary zones: tcp, tls, or quic. Null for stub zones.</param>
/// <param name="TsigKey">Secondary zones: the key transfers are signed with, or null.</param>
/// <param name="ValidateZone">Secondary zones: whether a transfer must pass its ZONEMD check. Null for stub.</param>
internal sealed record ZonePrimaryOptions(
    IReadOnlyList<string> Servers,
    string? TransferProtocol,
    string? TsigKey,
    bool? ValidateZone
);

/// <param name="Transfer">Null for stub zones, as are notify and updates.</param>
/// <param name="Primary">Where a secondary or stub zone copies from; null for primary and forwarder zones.</param>
/// <param name="TsigKeyNames">
/// Read only: every TSIG key the server has, by name, to pick from. Secrets stay under settings.
/// </param>
internal sealed record ZoneOptionsResponse(
    ZoneQueryAccessOptions QueryAccess,
    ZoneTransferOptions? Transfer,
    ZoneNotifyOptions? Notify,
    ZoneUpdateOptions? Updates,
    ZonePrimaryOptions? Primary,
    IReadOnlyList<string> TsigKeyNames
);

internal sealed record ZoneQueryAccessRequest(string? Mode, IReadOnlyList<string?>? Networks);

internal sealed record ZoneTransferRequest(
    string? Mode,
    IReadOnlyList<string?>? Networks,
    IReadOnlyList<string?>? TsigKeys
);

internal sealed record ZoneNotifyRequest(string? Mode, IReadOnlyList<string?>? Servers);

internal sealed record ZoneUpdatePolicyRequest(
    string? TsigKey,
    IReadOnlyList<string?>? Names,
    IReadOnlyList<string?>? Types
);

internal sealed record ZoneUpdateRequest(
    string? Mode,
    IReadOnlyList<string?>? Networks,
    IReadOnlyList<ZoneUpdatePolicyRequest?>? Policies
);

internal sealed record ZonePrimaryRequest(
    IReadOnlyList<string?>? Servers,
    string? TransferProtocol,
    string? TsigKey,
    bool? ValidateZone
);

/// <summary>The GET body; <c>tsigKeyNames</c> is read only and ignored.</summary>
internal sealed record ZoneOptionsRequest(
    ZoneQueryAccessRequest? QueryAccess,
    ZoneTransferRequest? Transfer,
    ZoneNotifyRequest? Notify,
    ZoneUpdateRequest? Updates,
    ZonePrimaryRequest? Primary
);

/// <summary>
/// /api/v1/zones/{name}/options: who may query, transfer, and update a zone, whom it notifies, and where a
/// secondary or stub zone copies from. GET needs view on the zone. PUT replaces every section the zone's type has
/// after checking all of them, and needs delete on the zone, as upstream asks, since these settings decide who
/// may read and change it. Settings that name the zone's own name servers are refused where the type has none
/// of its own: query access in stub and forwarder zones, and the rest in forwarder zones, plus updates in
/// secondary zones.
/// </summary>
internal sealed class ZoneOptionsEndpoints
{
    private readonly IApiHost _host;

    private ZoneOptionsEndpoints(IApiHost host)
    {
        _host = host;
    }

    public static void Map(RouteGroupBuilder zones, IApiHost host)
    {
        ZoneOptionsEndpoints endpoints = new(host);
        zones.MapGet("/{name}/options", endpoints.Get);
        zones.MapPut("/{name}/options", endpoints.ReplaceAsync);
    }

    private IResult Get(HttpContext context, string name) =>
        ApiJson.Ok(Describe(ZoneAccess.Require(_host, context, name, PermissionFlag.View), _host.DnsServer));

    private async Task<IResult> ReplaceAsync(HttpContext context, string name, CancellationToken cancellationToken)
    {
        AuthZoneInfo zone = ZoneAccess.Require(_host, context, name, PermissionFlag.Delete);
        ZoneOptionsRequest body = await ApiJson.ReadBodyAsync<ZoneOptionsRequest>(context.Request, cancellationToken);
        DnsServer server = _host.DnsServer;
        FieldErrors errors = new();

        AuthZoneType type = zone.Type;
        bool stub = type == AuthZoneType.Stub;
        bool forwarder = type == AuthZoneType.Forwarder;
        bool copies = type is AuthZoneType.Secondary or AuthZoneType.Stub;

        // Query access
        AuthZoneQueryAccess queryAccess = AuthZoneQueryAccess.Deny;
        List<NetworkAccessControl> queryNetworks = [];
        if (body.QueryAccess is null)
        {
            errors.Add("queryAccess", FieldErrors.Required);
        }
        else
        {
            queryAccess = ReadMode(body.QueryAccess.Mode, "queryAccess.mode", QueryAccessModes, !(stub || forwarder),
                errors);
            queryNetworks = errors.AccessList(body.QueryAccess.Networks, "queryAccess.networks");
        }

        // Zone transfer
        AuthZoneTransfer transfer = AuthZoneTransfer.Deny;
        List<NetworkAccessControl> transferNetworks = [];
        HashSet<string> transferKeys = new(StringComparer.Ordinal);
        if (Section(body.Transfer, "transfer", !stub, errors) is ZoneTransferRequest transferBody)
        {
            transfer = ReadMode(transferBody.Mode, "transfer.mode", TransferModes, !forwarder, errors);
            transferNetworks = errors.AccessList(transferBody.Networks, "transfer.networks");

            if (transferBody.TsigKeys is null)
                errors.Add("transfer.tsigKeys", FieldErrors.Required);

            foreach (string? key in transferBody.TsigKeys ?? [])
            {
                string? kept = zone.ZoneTransferTsigKeyNames?.FirstOrDefault(
                    known => string.Equals(known, Normalize(key), StringComparison.Ordinal)
                );
                if (ZoneEndpoints.ReadTsigKey(server, key, "transfer.tsigKeys", errors, kept) is string keyName)
                    transferKeys.Add(keyName);
                else if (string.IsNullOrWhiteSpace(key))
                    errors.Add("transfer.tsigKeys", "Remove the empty entry.");
            }
        }

        // Notify
        AuthZoneNotify notify = AuthZoneNotify.None;
        List<IPAddress> notifyServers = [];
        if (Section(body.Notify, "notify", !stub, errors) is ZoneNotifyRequest notifyBody)
        {
            notify = ReadMode(notifyBody.Mode, "notify.mode", NotifyModes, !forwarder, errors);
            notifyServers = errors.List(
                notifyBody.Servers,
                "notify.servers",
                static (string text, [NotNullWhen(true)] out IPAddress? value) => IPAddress.TryParse(text, out value),
                "isn't an IP address."
            );
        }

        // Dynamic updates
        AuthZoneUpdate update = AuthZoneUpdate.Deny;
        List<NetworkAccessControl> updateNetworks = [];
        Dictionary<string, IReadOnlyDictionary<string, IReadOnlyList<DnsResourceRecordType>>>? policies = null;
        if (Section(body.Updates, "updates", !stub, errors) is ZoneUpdateRequest updateBody)
        {
            bool byNameServers = type == AuthZoneType.Primary;
            update = ReadMode(updateBody.Mode, "updates.mode", UpdateModes, byNameServers, errors);
            updateNetworks = errors.AccessList(updateBody.Networks, "updates.networks");

            if (type == AuthZoneType.Secondary)
            {
                if (updateBody.Policies is { Count: > 0 })
                    errors.Add("updates.policies", "A secondary zone passes updates on to its primary, so has none.");
            }
            else
            {
                policies = ReadPolicies(updateBody.Policies, zone, server, errors);
            }
        }

        // Primary servers
        List<NameServerAddress> primaryServers = [];
        DnsTransportProtocol transferProtocol = DnsTransportProtocol.Udp;
        string? primaryKey = null;
        bool validateZone = false;
        if (Section(body.Primary, "primary", copies, errors) is ZonePrimaryRequest primaryBody)
        {
            if (stub)
            {
                if ((primaryBody.TransferProtocol is not null) || (primaryBody.TsigKey is not null)
                    || (primaryBody.ValidateZone is not null))
                {
                    errors.Add("primary", "A stub zone takes only servers, which it asks over UDP.");
                }
            }
            else
            {
                if (primaryBody.TransferProtocol is null)
                    errors.Add("primary.transferProtocol", FieldErrors.Required);

                transferProtocol = ZoneEndpoints.ReadTransferProtocol(
                    primaryBody.TransferProtocol,
                    "primary.transferProtocol",
                    errors
                );
                primaryKey = ZoneEndpoints.ReadTsigKey(
                    server,
                    primaryBody.TsigKey,
                    "primary.tsigKey",
                    errors,
                    zone.PrimaryZoneTransferTsigKeyName
                );
                validateZone = errors.Flag(primaryBody.ValidateZone, "primary.validateZone");
            }

            if (primaryBody.Servers is null)
                errors.Add("primary.servers", FieldErrors.Required);
            else
            {
                primaryServers = ZoneEndpoints.ReadPrimaryServers(
                    primaryBody.Servers,
                    transferProtocol,
                    stub,
                    "primary.servers",
                    errors
                );
            }
        }

        if (errors.Any)
            return errors.ToProblem();

        zone.QueryAccess = queryAccess;
        zone.QueryAccessNetworkACL = queryNetworks;

        if (!stub)
        {
            zone.ZoneTransfer = transfer;
            zone.ZoneTransferNetworkACL = transferNetworks;
            zone.ZoneTransferTsigKeyNames = transferKeys;
            zone.Notify = notify;
            zone.NotifyNameServers = notifyServers;
            zone.Update = update;
            zone.UpdateNetworkACL = updateNetworks;

            if (type != AuthZoneType.Secondary)
                zone.UpdateSecurityPolicies = policies;
        }

        if (copies)
        {
            if (!stub)
            {
                zone.PrimaryZoneTransferProtocol = transferProtocol;
                zone.PrimaryZoneTransferTsigKeyName = primaryKey;
                zone.ValidateZone = validateZone;
            }

            zone.PrimaryNameServerAddresses = primaryServers;
        }

        await _host.DnsServer.AuthZoneManager.SaveZoneAsync(zone.Name);
        _host.Log.Write(
            _host.GetClientEndPoint(context),
            "[" + ApiCaller.Require(context).User.Username + "] " + zone.TypeName + " zone options were updated: "
            + zone.DisplayName
        );

        return ApiJson.Ok(Describe(zone, server));
    }

    private static readonly (string Name, AuthZoneQueryAccess Value, bool NamesZoneNameServers)[] QueryAccessModes =
    [
        ("nobody", AuthZoneQueryAccess.Deny, false),
        ("anyone", AuthZoneQueryAccess.Allow, false),
        ("privateNetworks", AuthZoneQueryAccess.AllowOnlyPrivateNetworks, false),
        ("zoneNameServers", AuthZoneQueryAccess.AllowOnlyZoneNameServers, true),
        ("listed", AuthZoneQueryAccess.UseSpecifiedNetworkACL, false),
        ("zoneNameServersAndListed", AuthZoneQueryAccess.AllowZoneNameServersAndUseSpecifiedNetworkACL, true),
    ];

    private static readonly (string Name, AuthZoneTransfer Value, bool NamesZoneNameServers)[] TransferModes =
    [
        ("nobody", AuthZoneTransfer.Deny, false),
        ("anyone", AuthZoneTransfer.Allow, false),
        ("zoneNameServers", AuthZoneTransfer.AllowOnlyZoneNameServers, true),
        ("listed", AuthZoneTransfer.UseSpecifiedNetworkACL, false),
        ("zoneNameServersAndListed", AuthZoneTransfer.AllowZoneNameServersAndUseSpecifiedNetworkACL, true),
    ];

    private static readonly (string Name, AuthZoneNotify Value, bool NamesZoneNameServers)[] NotifyModes =
    [
        ("off", AuthZoneNotify.None, false),
        ("zoneNameServers", AuthZoneNotify.ZoneNameServers, true),
        ("listed", AuthZoneNotify.SpecifiedNameServers, false),
        ("zoneNameServersAndListed", AuthZoneNotify.BothZoneAndSpecifiedNameServers, true),
    ];

    private static readonly (string Name, AuthZoneUpdate Value, bool NamesZoneNameServers)[] UpdateModes =
    [
        ("nobody", AuthZoneUpdate.Deny, false),
        ("anyone", AuthZoneUpdate.Allow, false),
        ("zoneNameServers", AuthZoneUpdate.AllowOnlyZoneNameServers, true),
        ("listed", AuthZoneUpdate.UseSpecifiedNetworkACL, false),
        ("zoneNameServersAndListed", AuthZoneUpdate.AllowZoneNameServersAndUseSpecifiedNetworkACL, true),
    ];

    /// <summary>A mode by its name, refusing one that names the zone's name servers where the zone has none.</summary>
    private static T ReadMode<T>(
        string? value,
        string field,
        (string Name, T Value, bool NamesZoneNameServers)[] modes,
        bool hasNameServers,
        FieldErrors errors
    )
    {
        IEnumerable<(string Name, T Value, bool NamesZoneNameServers)> allowed =
            modes.Where(mode => hasNameServers || !mode.NamesZoneNameServers);

        foreach ((string name, T mode, _) in allowed)
        {
            if (string.Equals(name, value, StringComparison.Ordinal))
                return mode;
        }

        errors.Add(
            field,
            value is null ? FieldErrors.Required : "Must be " + Words(allowed.Select(static mode => mode.Name)) + "."
        );
        return modes[0].Value;
    }

    private static string NameOf<T>((string Name, T Value, bool NamesZoneNameServers)[] modes, T value)
        where T : struct, Enum
    {
        foreach ((string name, T mode, _) in modes)
        {
            if (EqualityComparer<T>.Default.Equals(mode, value))
                return name;
        }

        throw new ArgumentOutOfRangeException(nameof(value), value, "Not a zone option the API names.");
    }

    /// <summary>"a, b, or c".</summary>
    private static string Words(IEnumerable<string> names)
    {
        string[] list = [.. names];
        return list.Length switch
        {
            1 => list[0],
            2 => list[0] + " or " + list[1],
            _ => string.Join(", ", list[..^1]) + ", or " + list[^1],
        };
    }

    /// <summary>
    /// A section the zone's type has, which is required, or one it hasn't, which must be null. Returns the section
    /// to read, or null.
    /// </summary>
    private static T? Section<T>(T? section, string field, bool applies, FieldErrors errors)
        where T : class
    {
        if (applies && (section is null))
            errors.Add(field, FieldErrors.Required);
        else if (!applies && (section is not null))
            errors.Add(field, "This zone's type has no " + field + " options. Send null.");

        return applies ? section : null;
    }

    private static Dictionary<string, IReadOnlyDictionary<string, IReadOnlyList<DnsResourceRecordType>>>? ReadPolicies(
        IReadOnlyList<ZoneUpdatePolicyRequest?>? values,
        AuthZoneInfo zone,
        DnsServer server,
        FieldErrors errors
    )
    {
        if (values is null)
        {
            errors.Add("updates.policies", FieldErrors.Required);
            return null;
        }

        if (values.Count > FieldErrors.MaxListLength)
        {
            errors.Add("updates.policies", "List at most 255 policies.");
            return null;
        }

        Dictionary<string, Dictionary<string, List<DnsResourceRecordType>>> byKey = new(StringComparer.Ordinal);

        for (int i = 0; i < values.Count; i++)
        {
            string at = "updates.policies[" + i.ToString(CultureInfo.InvariantCulture) + "]";
            ZoneUpdatePolicyRequest? policy = values[i];
            if (policy is null)
            {
                errors.Add(at, FieldErrors.Required);
                continue;
            }

            string? kept = zone.UpdateSecurityPolicies?.Keys.FirstOrDefault(
                known => string.Equals(known, Normalize(policy.TsigKey), StringComparison.Ordinal)
            );
            string? key = ZoneEndpoints.ReadTsigKey(server, policy.TsigKey, at + ".tsigKey", errors, kept);
            if ((key is null) && !errors.Has(at + ".tsigKey"))
                errors.Add(at + ".tsigKey", FieldErrors.Required);

            List<string> names = ReadPolicyNames(policy.Names, zone.Name, at + ".names", errors);
            List<DnsResourceRecordType> types = ReadTypes(policy.Types, at + ".types", errors);

            if ((key is null) || errors.Has(at + ".names") || errors.Has(at + ".types"))
                continue;

            if (!byKey.TryGetValue(key, out Dictionary<string, List<DnsResourceRecordType>>? byName))
            {
                byName = new Dictionary<string, List<DnsResourceRecordType>>(StringComparer.Ordinal);
                byKey[key] = byName;
            }

            foreach (string name in names)
            {
                if (!byName.TryGetValue(name, out List<DnsResourceRecordType>? merged))
                {
                    merged = [];
                    byName[name] = merged;
                }

                foreach (DnsResourceRecordType type in types)
                {
                    if (!merged.Contains(type))
                        merged.Add(type);
                }
            }
        }

        Dictionary<string, IReadOnlyDictionary<string, IReadOnlyList<DnsResourceRecordType>>> policies =
            new(byKey.Count, StringComparer.Ordinal);

        foreach ((string key, Dictionary<string, List<DnsResourceRecordType>> byName) in byKey)
        {
            policies[key] = byName.ToDictionary(
                static entry => entry.Key,
                static entry => (IReadOnlyList<DnsResourceRecordType>)entry.Value,
                StringComparer.Ordinal
            );
        }

        return policies;
    }

    /// <summary>Names in the zone, each of which may start with <c>*.</c> for the names below it.</summary>
    private static List<string> ReadPolicyNames(
        IReadOnlyList<string?>? values,
        string zoneName,
        string field,
        FieldErrors errors
    )
    {
        List<string> names = [];
        if ((values is null) || (values.Count == 0))
        {
            errors.Add(field, "List at least one name.");
            return names;
        }

        foreach (string? value in values)
        {
            string text = value?.Trim() ?? "";
            bool wildcard = text.StartsWith("*.", StringComparison.Ordinal);
            string rest = wildcard ? text[2..] : text;

            if ((rest.Length == 0) || !ApiDomainName.TryNormalize(rest, out string name)
                || !(name.Equals(zoneName, StringComparison.Ordinal)
                    || name.EndsWith("." + zoneName, StringComparison.Ordinal)))
            {
                errors.Add(field, "'" + FieldErrors.Shorten(text) + "' isn't a name in this zone.");
                continue;
            }

            names.Add(wildcard ? "*." + name : name);
        }

        return names;
    }

    private static List<DnsResourceRecordType> ReadTypes(
        IReadOnlyList<string?>? values,
        string field,
        FieldErrors errors
    )
    {
        List<DnsResourceRecordType> types = [];
        if ((values is null) || (values.Count == 0))
        {
            errors.Add(field, "List at least one record type, or ANY.");
            return types;
        }

        foreach (string? value in values)
        {
            string text = value?.Trim() ?? "";
            if ((text.Length > 0) && char.IsAsciiLetter(text[0])
                && Enum.TryParse(text, true, out DnsResourceRecordType type) && Enum.IsDefined(type))
            {
                if (!types.Contains(type))
                    types.Add(type);
            }
            else
            {
                errors.Add(field, "'" + FieldErrors.Shorten(text) + "' isn't a record type.");
            }
        }

        return types;
    }

    private static string Normalize(string? keyName) => (keyName ?? "").Trim().TrimEnd('.').ToLowerInvariant();

    internal static ZoneOptionsResponse Describe(AuthZoneInfo zone, DnsServer server)
    {
        bool stub = zone.Type == AuthZoneType.Stub;
        bool secondary = zone.Type == AuthZoneType.Secondary;

        ZoneQueryAccessOptions queryAccess = new(
            NameOf(QueryAccessModes, zone.QueryAccess),
            Networks(zone.QueryAccessNetworkACL)
        );

        ZoneTransferOptions? transfer = stub
            ? null
            : new ZoneTransferOptions(
                NameOf(TransferModes, zone.ZoneTransfer),
                Networks(zone.ZoneTransferNetworkACL),
                [.. (zone.ZoneTransferTsigKeyNames ?? new HashSet<string>()).Order(StringComparer.Ordinal)]
            );

        ZoneNotifyOptions? notify = stub
            ? null
            : new ZoneNotifyOptions(
                NameOf(NotifyModes, zone.Notify),
                [.. (zone.NotifyNameServers ?? []).Select(static address => address.ToString())]
            );

        ZoneUpdateOptions? updates = stub
            ? null
            : new ZoneUpdateOptions(
                NameOf(UpdateModes, zone.Update),
                Networks(zone.UpdateNetworkACL),
                secondary ? null : Policies(zone.UpdateSecurityPolicies)
            );

        ZonePrimaryOptions? primary = (stub || secondary)
            ? new ZonePrimaryOptions(
                [.. (zone.PrimaryNameServerAddresses ?? []).Select(static address => address.OriginalAddress)],
                secondary ? TransferProtocolName(zone.PrimaryZoneTransferProtocol) : null,
                secondary && !string.IsNullOrEmpty(zone.PrimaryZoneTransferTsigKeyName)
                    ? zone.PrimaryZoneTransferTsigKeyName
                    : null,
                secondary ? zone.ValidateZone : null
            )
            : null;

        List<string> keyNames = [.. (server.TsigKeys ?? new Dictionary<string, TsigKey>()).Keys
            .Order(StringComparer.Ordinal)];

        return new ZoneOptionsResponse(queryAccess, transfer, notify, updates, primary, keyNames);
    }

    private static List<string> Networks(IReadOnlyCollection<NetworkAccessControl>? networks) =>
        [.. (networks ?? []).Select(static network => network.ToString())];

    /// <summary>One policy per key and type list, holding every name that list applies to.</summary>
    private static List<ZoneUpdatePolicy> Policies(
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, IReadOnlyList<DnsResourceRecordType>>>? policies
    )
    {
        List<ZoneUpdatePolicy> items = [];

        foreach ((string key, IReadOnlyDictionary<string, IReadOnlyList<DnsResourceRecordType>> byName)
            in (policies ?? new Dictionary<string, IReadOnlyDictionary<string, IReadOnlyList<DnsResourceRecordType>>>())
                .OrderBy(static entry => entry.Key, StringComparer.Ordinal))
        {
            IEnumerable<IGrouping<string, KeyValuePair<string, IReadOnlyList<DnsResourceRecordType>>>> groups = byName
                .OrderBy(static entry => entry.Key, StringComparer.Ordinal)
                .GroupBy(static entry => string.Join(',', entry.Value));

            foreach (IGrouping<string, KeyValuePair<string, IReadOnlyList<DnsResourceRecordType>>> group in groups)
            {
                items.Add(new ZoneUpdatePolicy(
                    key,
                    [.. group.Select(static entry => entry.Key)],
                    [.. group.First().Value.Select(static type => type.ToString())]
                ));
            }
        }

        return items;
    }

    private static string TransferProtocolName(DnsTransportProtocol protocol) =>
        protocol switch
        {
            DnsTransportProtocol.Tls => "tls",
            DnsTransportProtocol.Quic => "quic",
            _ => "tcp",
        };
}
