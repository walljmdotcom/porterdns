#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using DnsServerCore.Auth;
using DnsServerCore.Dns;
using DnsServerCore.Dns.ZoneManagers;
using DnsServerCore.Dns.Zones;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using TechnitiumLibrary.Net;
using TechnitiumLibrary.Net.Dns;
using TechnitiumLibrary.Net.Dns.ResourceRecords;

namespace DnsServerCore.Api;

/// <param name="PrimaryServers">The servers the zone copies from, as entered; empty to find them by NS lookup.</param>
/// <param name="Failed">Whether the last refresh failed.</param>
/// <param name="Expired">Whether the copy is past its SOA expire time, or the zone has never refreshed.</param>
/// <param name="ValidationFailed">Whether the last transfer failed its ZONEMD check; false for stub zones.</param>
internal sealed record ZoneSyncResponse(
    IReadOnlyList<string> PrimaryServers,
    bool Failed,
    bool Expired,
    bool ValidationFailed
);

/// <param name="Type">primary, secondary, stub, or forwarder.</param>
/// <param name="Dnssec">unsigned, nsec, or nsec3.</param>
/// <param name="Sync">How a secondary or stub zone's copy stands; null for primary and forwarder zones.</param>
/// <param name="ExpiresAt">When a secondary or stub zone's copy expires, or null.</param>
/// <param name="NotifyFailed">The servers the last NOTIFY didn't reach.</param>
internal sealed record ZoneResponse(
    string Name,
    string Type,
    bool Enabled,
    string Dnssec,
    uint Serial,
    DateTime LastModifiedAt,
    ZoneSyncResponse? Sync,
    DateTime? ExpiresAt,
    IReadOnlyList<string> NotifyFailed
);

/// <param name="Type">default (the server's proxy), none, http, or socks5.</param>
/// <param name="Password">Write-only.</param>
internal sealed record ZoneProxyRequest(string? Type, string? Address, int? Port, string? Username, string? Password);

/// <param name="Protocol">udp, tcp, tls, https, or quic.</param>
/// <param name="Address">A name server address, or this-server to resolve through this server.</param>
internal sealed record ZoneForwarderRequest(
    string? Protocol,
    string? Address,
    bool? DnssecValidation,
    ZoneProxyRequest? Proxy
);

/// <param name="Name">A domain name, or an address or network for its reverse zone.</param>
/// <param name="TransferProtocol">Secondary zones: tcp, tls, or quic.</param>
/// <param name="ZoneFile">Primary zones: zone file text whose records the new zone starts with.</param>
internal sealed record CreateZoneRequest(
    string? Name,
    string? Type,
    IReadOnlyList<string?>? PrimaryServers,
    string? TransferProtocol,
    string? TsigKey,
    bool? ValidateZone,
    ZoneForwarderRequest? Forwarder,
    string? ZoneFile
);

internal sealed record CloneZoneRequest(string? Name);

internal sealed record ConvertZoneRequest(string? Type);

/// <summary>
/// Zones under /api/v1/zones, in the zones section with a grant checked on each zone. Listing shows only the zones
/// the caller can view. Creating or cloning a zone grants all three flags on it to the creator, Administrators, and
/// DNS Administrators, and a clone also takes its source's grants, as upstream does.
/// </summary>
internal sealed class ZoneEndpoints
{
    private const string NameMessage =
        "Enter a domain name, such as home.example, or an address or network for its reverse zone.";

    private readonly IApiHost _host;

    private ZoneEndpoints(IApiHost host)
    {
        _host = host;
    }

    private AuthZoneManager Zones => _host.DnsServer.AuthZoneManager;

    public static void Map(RouteGroupBuilder api, IApiHost host)
    {
        ZoneEndpoints endpoints = new(host);
        RouteGroupBuilder zones = api.MapGroup("/zones").RequireSection(PermissionSection.Zones);

        zones.MapGet("", endpoints.List);
        zones.MapPost("", endpoints.CreateAsync);
        zones.MapGet("/{name}", endpoints.Get);
        zones.MapPatch("/{name}", endpoints.PatchAsync);
        zones.MapDelete("/{name}", endpoints.DeleteAsync);
        zones.MapPost("/{name}/clone", endpoints.CloneAsync);
        zones.MapPost("/{name}/convert", endpoints.ConvertAsync)
            .RequirePermission(PermissionSection.Zones, PermissionFlag.Delete);
        zones.MapPost("/{name}/resync", endpoints.Resync);

        ZoneFileEndpoints.Map(zones, host);
        ZoneOptionsEndpoints.Map(zones, host);
        ZoneRecordEndpoints.Map(zones, host);
        ZoneDnssecEndpoints.Map(zones, host);
    }

    private IResult List(HttpContext context)
    {
        User user = ApiCaller.Require(context).User;
        AuthManager authManager = _host.AuthManager;

        List<ZoneResponse> items = [.. Zones.GetAllZones()
            .Where(zone => authManager.IsPermitted(PermissionSection.Zones, zone.Name, user, PermissionFlag.View))
            .Select(Describe)];

        return ApiJson.Ok(new ItemsResponse<ZoneResponse>(items));
    }

    private IResult Get(HttpContext context, string name) =>
        ApiJson.Ok(Describe(ZoneAccess.Require(_host, context, name, PermissionFlag.View)));

    private async Task<IResult> CreateAsync(HttpContext context, CancellationToken cancellationToken)
    {
        UserSession caller = ApiCaller.Require(context);
        CreateZoneRequest body = await ApiJson.ReadBodyAsync<CreateZoneRequest>(context.Request, cancellationToken);
        FieldErrors errors = new();

        string? name = ReadNewZoneName(body.Name, "name", errors);
        AuthZoneType type = body.Type switch
        {
            "primary" => AuthZoneType.Primary,
            "secondary" => AuthZoneType.Secondary,
            "stub" => AuthZoneType.Stub,
            "forwarder" => AuthZoneType.Forwarder,
            null => Invalid(errors, "type", FieldErrors.Required),
            _ => Invalid(errors, "type", "Must be primary, secondary, stub, or forwarder."),
        };

        bool copies = type is AuthZoneType.Secondary or AuthZoneType.Stub;
        if (type != AuthZoneType.Unknown)
        {
            bool secondary = type == AuthZoneType.Secondary;
            NotFor(errors, !copies && (body.PrimaryServers is not null), "primaryServers", "secondary and stub");
            NotFor(errors, !secondary && (body.TransferProtocol is not null), "transferProtocol", "secondary");
            NotFor(errors, !secondary && (body.TsigKey is not null), "tsigKey", "secondary");
            NotFor(errors, !secondary && (body.ValidateZone is not null), "validateZone", "secondary");
            NotFor(errors, (type != AuthZoneType.Forwarder) && (body.Forwarder is not null), "forwarder", "forwarder");
            NotFor(errors, (type != AuthZoneType.Primary) && (body.ZoneFile is not null), "zoneFile", "primary");
        }

        DnsTransportProtocol transferProtocol = type == AuthZoneType.Secondary
            ? ReadTransferProtocol(body.TransferProtocol, "transferProtocol", errors)
            : DnsTransportProtocol.Udp;
        List<NameServerAddress> primaryServers = copies
            ? ReadPrimaryServers(
                body.PrimaryServers ?? [],
                transferProtocol,
                type == AuthZoneType.Stub,
                "primaryServers",
                errors
            )
            : [];
        string? tsigKey = type == AuthZoneType.Secondary
            ? ReadTsigKey(_host.DnsServer, body.TsigKey, "tsigKey", errors, null)
            : null;
        DnsForwarderRecordData? forwarder = type == AuthZoneType.Forwarder
            ? ReadForwarder(body.Forwarder, "forwarder", 0, null, errors)
            : null;

        if (errors.Any || (name is null))
            return errors.ToProblem();

        List<DnsResourceRecord>? records = body.ZoneFile is string zoneFile
            ? await ZoneFileEndpoints.ReadZoneFileAsync(Zones, name, zoneFile, "zoneFile")
            : null;

        if (Zones.GetAuthZoneInfo(name) is not null)
            return ApiProblem.Conflict("A zone with this name exists.");

        AuthZoneInfo? zone;
        switch (type)
        {
            case AuthZoneType.Secondary:
            case AuthZoneType.Stub:
                try
                {
                    zone = type == AuthZoneType.Secondary
                        ? await Zones.CreateSecondaryZoneAsync(
                            name,
                            primaryServers.Count == 0 ? null : primaryServers,
                            transferProtocol,
                            tsigKey,
                            body.ValidateZone ?? false
                        )
                        : await Zones.CreateStubZoneAsync(name, primaryServers.Count == 0 ? null : primaryServers);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _host.Log.Write(_host.GetClientEndPoint(context), "Zone '" + name + "' couldn't be created.", ex);
                    errors.Add("primaryServers", "No primary server answered with the zone's SOA record.");
                    return errors.ToProblem();
                }

                break;

            case AuthZoneType.Forwarder when forwarder is not null:
                zone = Zones.CreateForwarderZone(
                    name,
                    forwarder.Protocol,
                    forwarder.Forwarder,
                    forwarder.DnssecValidation,
                    forwarder.ProxyType,
                    forwarder.ProxyAddress,
                    forwarder.ProxyPort,
                    forwarder.ProxyUsername,
                    forwarder.ProxyPassword,
                    null
                );
                break;

            default:
                zone = Zones.CreatePrimaryZone(name);
                break;
        }

        if (zone is null)
            return ApiProblem.Conflict("A zone with this name exists.");

        _host.AuthManager.GrantNewZone(zone.Name, caller.User);
        await _host.AuthManager.SaveAsync();
        _host.DnsServer.CacheZoneManager.DeleteZone(zone.Name);

        if (records is not null)
        {
            try
            {
                Zones.ImportRecords(zone.Name, records, true, false, false);
            }
            catch (Exception ex) when (ex is DnsServerException or InvalidOperationException or ArgumentException)
            {
                _host.Log.Write(_host.GetClientEndPoint(context), "Zone '" + name + "' refused its zone file.", ex);
                await RemoveZoneAsync(zone);
                errors.Add("zoneFile", ZoneFileEndpoints.RefusedMessage);
                return errors.ToProblem();
            }
        }

        await Zones.SaveZoneAsync(zone.Name);
        Logged(context, zone.TypeName + " zone was created: " + zone.DisplayName);
        return ApiJson.Created(Describe(zone));
    }

    /// <summary>Turns a zone on or off, from a merge patch of <c>enabled</c>.</summary>
    private async Task<IResult> PatchAsync(HttpContext context, string name, CancellationToken cancellationToken)
    {
        AuthZoneInfo zone = ZoneAccess.Require(_host, context, name, PermissionFlag.Modify);
        MergePatch patch = await ApiJson.ReadMergePatchAsync(context.Request, cancellationToken);

        bool hasEnabled = patch.TryGetBoolean("enabled", out bool enabled);
        if (patch.Errors.Count > 0)
            return ApiProblem.ValidationFailed(patch.Errors);

        if (hasEnabled && (zone.Disabled == enabled))
        {
            zone.Disabled = !enabled;
            await Zones.SaveZoneAsync(zone.Name);
            _host.DnsServer.CacheZoneManager.DeleteZone(zone.Name);
            string change = enabled ? "enabled" : "disabled";
            Logged(context, zone.TypeName + " zone was " + change + ": " + zone.DisplayName);
        }

        return ApiJson.Ok(Describe(zone));
    }

    private async Task<IResult> DeleteAsync(HttpContext context, string name)
    {
        AuthZoneInfo zone = ZoneAccess.Require(_host, context, name, PermissionFlag.Delete);

        if (!await RemoveZoneAsync(zone))
            return ApiProblem.NotFound();

        Logged(context, zone.TypeName + " zone was deleted: " + zone.DisplayName);
        return TypedResults.NoContent();
    }

    /// <summary>
    /// Makes a new zone holding the source's records and options. The source needs view; the clone's SOA names the
    /// responsible person a new zone gets.
    /// </summary>
    private async Task<IResult> CloneAsync(HttpContext context, string name, CancellationToken cancellationToken)
    {
        UserSession caller = ApiCaller.Require(context);
        AuthZoneInfo source = ZoneAccess.Require(_host, context, name, PermissionFlag.View);
        CloneZoneRequest body = await ApiJson.ReadBodyAsync<CloneZoneRequest>(context.Request, cancellationToken);

        FieldErrors errors = new();
        string? cloneName = ReadNewZoneName(body.Name, "name", errors);
        if (errors.Any || (cloneName is null))
            return errors.ToProblem();

        if (source.Type is not (AuthZoneType.Primary or AuthZoneType.Forwarder))
            return ApiProblem.Conflict("Only primary and forwarder zones can be cloned.");

        if (Zones.GetAuthZoneInfo(cloneName) is not null)
            return ApiProblem.Conflict("A zone with this name exists.");

        AuthZoneInfo clone = Zones.CloneZone(cloneName, source.Name);
        await Zones.SaveZoneAsync(clone.Name);

        _host.AuthManager.CopyZoneGrants(source.Name, clone.Name);
        _host.AuthManager.GrantNewZone(clone.Name, caller.User);
        await _host.AuthManager.SaveAsync();
        _host.DnsServer.CacheZoneManager.DeleteZone(clone.Name);

        Logged(
            context,
            source.TypeName + " zone '" + source.DisplayName + "' was cloned as '" + clone.DisplayName + "'."
        );
        return ApiJson.Created(Describe(clone));
    }

    /// <summary>
    /// Converts a zone to another type, keeping its records and options where the new type has them. Needs delete,
    /// as upstream asks, since the new type drops what it can't hold.
    /// </summary>
    private async Task<IResult> ConvertAsync(HttpContext context, string name, CancellationToken cancellationToken)
    {
        AuthZoneInfo zone = ZoneAccess.Require(_host, context, name, PermissionFlag.Delete);
        ConvertZoneRequest body = await ApiJson.ReadBodyAsync<ConvertZoneRequest>(context.Request, cancellationToken);
        FieldErrors errors = new();

        AuthZoneType type = body.Type switch
        {
            "primary" => AuthZoneType.Primary,
            "forwarder" => AuthZoneType.Forwarder,
            "secondary" or "stub" => Invalid(errors, "type", "A zone can't be converted to a " + body.Type + " zone."),
            null => Invalid(errors, "type", FieldErrors.Required),
            _ => Invalid(errors, "type", "Must be primary or forwarder."),
        };

        if (!errors.Any)
        {
            string? refused = (zone.Type, type) switch
            {
                _ when zone.Type == type => "The zone is already a " + TypeName(type) + " zone.",
                (AuthZoneType.Primary, AuthZoneType.Forwarder) => null,
                (AuthZoneType.Secondary, _) => null,
                (AuthZoneType.Forwarder, AuthZoneType.Primary) => null,
                (AuthZoneType.Stub, _) => "A stub zone can't be converted.",
                _ => "A " + TypeName(zone.Type) + " zone converts only to a forwarder zone.",
            };

            if (refused is not null)
                errors.Add("type", refused);
        }

        if (errors.Any)
            return errors.ToProblem();

        if ((zone.Type == AuthZoneType.Primary) && (zone.ApexZone.DnssecStatus != AuthZoneDnssecStatus.Unsigned))
            return ApiProblem.Conflict("Unsign the zone first. Converting it would lose its DNSSEC keys.");

        AuthZoneInfo converted = Zones.ConvertZoneTypeTo(zone.Name, type);
        await Zones.SaveZoneAsync(converted.Name);
        _host.DnsServer.CacheZoneManager.DeleteZone(converted.Name);

        Logged(
            context,
            zone.TypeName + " zone '" + zone.DisplayName + "' was converted to " + converted.TypeName + "."
        );
        return ApiJson.Ok(Describe(converted));
    }

    /// <summary>Fetches a secondary or stub zone's whole copy again, in the background.</summary>
    private IResult Resync(HttpContext context, string name)
    {
        AuthZoneInfo zone = ZoneAccess.Require(_host, context, name, PermissionFlag.Modify);

        if (zone.Type is not (AuthZoneType.Secondary or AuthZoneType.Stub))
            return ApiProblem.Conflict("Only secondary and stub zones resync.");

        zone.TriggerResync();
        Logged(context, zone.TypeName + " zone resync was started: " + zone.DisplayName);
        return TypedResults.Accepted((string?)null);
    }

    /// <summary>Deletes a zone from memory and porter.db, its grants, and what the cache learned under it.</summary>
    private async Task<bool> RemoveZoneAsync(AuthZoneInfo zone)
    {
        if (!Zones.DeleteZone(zone))
            return false;

        await Zones.SaveZoneAsync(zone.Name);
        _host.AuthManager.RemoveAllPermissions(PermissionSection.Zones, zone.Name);
        await _host.AuthManager.SaveAsync();
        _host.DnsServer.CacheZoneManager.DeleteZone(zone.Name);
        return true;
    }

    private void Logged(HttpContext context, string message) =>
        _host.Log.Write(
            _host.GetClientEndPoint(context),
            "[" + ApiCaller.Require(context).User.Username + "] " + message
        );

    internal static ZoneResponse Describe(AuthZoneInfo zone)
    {
        bool copies = zone.Type is AuthZoneType.Secondary or AuthZoneType.Stub;

        ZoneSyncResponse? sync = copies
            ? new ZoneSyncResponse(
                [.. (zone.PrimaryNameServerAddresses ?? []).Select(static server => server.OriginalAddress)],
                zone.SyncFailed,
                zone.IsExpired,
                (zone.Type == AuthZoneType.Secondary) && zone.ValidationFailed
            )
            : null;

        DateTime? expiresAt = copies && (zone.Expiry != default) ? zone.Expiry : null;

        return new ZoneResponse(
            zone.Name,
            TypeName(zone.Type),
            !zone.Disabled,
            zone.ApexZone.DnssecStatus switch
            {
                AuthZoneDnssecStatus.SignedWithNSEC => "nsec",
                AuthZoneDnssecStatus.SignedWithNSEC3 => "nsec3",
                _ => "unsigned",
            },
            zone.ApexZone.GetZoneSoaSerial(),
            zone.LastModified,
            sync,
            expiresAt,
            zone.Type == AuthZoneType.Stub ? [] : zone.NotifyFailed
        );
    }

    internal static string TypeName(AuthZoneType type) =>
        type switch
        {
            AuthZoneType.Primary => "primary",
            AuthZoneType.Secondary => "secondary",
            AuthZoneType.Stub => "stub",
            AuthZoneType.Forwarder => "forwarder",
            _ => throw new ArgumentOutOfRangeException(nameof(type), type, "Not a zone type /api/v1 serves."),
        };

    /// <summary>
    /// The name of a zone to make: a domain name, or an address or network whose reverse zone is meant. The root
    /// zone can't be made, since a path can't name it.
    /// </summary>
    internal static string? ReadNewZoneName(string? value, string field, FieldErrors errors)
    {
        string text = value?.Trim() ?? "";
        if (text.Length == 0)
        {
            errors.Add(field, FieldErrors.Required);
            return null;
        }

        if ((text.Contains(':') || (text.Count(static c => c == '.') == 3))
            && IPAddress.TryParse(text, out IPAddress? address))
        {
            return address.GetReverseDomain().ToLowerInvariant();
        }

        if (text.Contains('/'))
        {
            if (NetworkAddress.TryParse(text, out NetworkAddress? network))
                return Zone.GetReverseZone(network.Address, network.PrefixLength).ToLowerInvariant();

            errors.Add(field, NameMessage);
            return null;
        }

        if (!ApiDomainName.TryNormalize(text, out string name))
        {
            errors.Add(field, NameMessage);
            return null;
        }

        if (name.Length == 0)
        {
            errors.Add(field, "The root zone can't be made through this API.");
            return null;
        }

        return name;
    }

    /// <summary>The protocol a secondary zone transfers over: tcp when absent, tls, or quic.</summary>
    internal static DnsTransportProtocol ReadTransferProtocol(string? value, string field, FieldErrors errors)
    {
        switch (value)
        {
            case null:
            case "tcp":
                return DnsTransportProtocol.Tcp;

            case "tls":
                return DnsTransportProtocol.Tls;

            case "quic":
                if (!SettingsStore.QuicSupported())
                    errors.Add(field, SettingsStore.NoQuicMessage);

                return DnsTransportProtocol.Quic;

            default:
                errors.Add(field, "Must be tcp, tls, or quic.");
                return DnsTransportProtocol.Tcp;
        }
    }

    /// <summary>
    /// Primary server addresses, each switched to the protocol the zone reaches them over. A stub zone's must use
    /// port 53, since it reads delegations the way a resolver would.
    /// </summary>
    internal static List<NameServerAddress> ReadPrimaryServers(
        IReadOnlyList<string?> values,
        DnsTransportProtocol protocol,
        bool stub,
        string field,
        FieldErrors errors
    )
    {
        List<NameServerAddress> servers = [];
        if (values.Count > FieldErrors.MaxListLength)
        {
            errors.Add(field, "List at most 255 servers.");
            return servers;
        }

        foreach (string? value in values)
        {
            string text = value ?? "";
            if (!ApiNameServer.TryParse(text, protocol, out NameServerAddress? server))
                errors.Add(field, "'" + FieldErrors.Shorten(text) + "' isn't a server address, such as 192.168.1.2.");
            else if (stub && (server.Port != 53))
                errors.Add(field, "'" + FieldErrors.Shorten(text) + "' isn't on port 53, which a stub zone asks.");
            else
                servers.Add(server);
        }

        return servers;
    }

    /// <summary>A TSIG key name from the server's settings, or null for none.</summary>
    /// <param name="kept">A key the zone already names, kept even if the settings no longer have it.</param>
    internal static string? ReadTsigKey(DnsServer server, string? value, string field, FieldErrors errors, string? kept)
    {
        string name = (value ?? "").Trim().TrimEnd('.').ToLowerInvariant();
        if (name.Length == 0)
            return null;

        if ((server.TsigKeys?.ContainsKey(name) ?? false) || string.Equals(name, kept, StringComparison.Ordinal))
            return name;

        errors.Add(field, "No TSIG key is named '" + FieldErrors.Shorten(name) + "'. Add it under Settings first.");
        return null;
    }

    /// <summary>A forwarder zone's forwarder or an FWD record's data, with errors under the field.</summary>
    /// <param name="existing">
    /// The record being replaced, whose proxy password is kept when the body sends none, but only for the same proxy.
    /// </param>
    internal static DnsForwarderRecordData? ReadForwarder(
        ZoneForwarderRequest? body,
        string field,
        byte priority,
        DnsForwarderRecordData? existing,
        FieldErrors errors
    )
    {
        if (body is null)
        {
            errors.Add(field, FieldErrors.Required);
            return null;
        }

        DnsTransportProtocol protocol = body.Protocol switch
        {
            null or "udp" => DnsTransportProtocol.Udp,
            "tcp" => DnsTransportProtocol.Tcp,
            "tls" => DnsTransportProtocol.Tls,
            "https" => DnsTransportProtocol.Https,
            "quic" => DnsTransportProtocol.Quic,
            _ => Invalid(
                errors,
                field + ".protocol",
                "Must be udp, tcp, tls, https, or quic.",
                DnsTransportProtocol.Udp
            ),
        };

        if ((protocol == DnsTransportProtocol.Quic) && !SettingsStore.QuicSupported())
            errors.Add(field + ".protocol", SettingsStore.NoQuicMessage);

        string address = body.Address?.Trim() ?? "";
        bool thisServer = address.Equals("this-server", StringComparison.Ordinal);
        if (address.Length == 0)
            errors.Add(field + ".address", FieldErrors.Required);
        else if (!thisServer && !ApiNameServer.TryParse(address, protocol, out _))
        {
            errors.Add(
                field + ".address",
                "Enter a server address, such as 192.168.1.1, a host name, an https:// URL, or this-server."
            );
        }

        ZoneProxyRequest? proxy = body.Proxy;
        DnsForwarderRecordProxyType proxyType = proxy?.Type switch
        {
            null or "default" => DnsForwarderRecordProxyType.DefaultProxy,
            "none" => DnsForwarderRecordProxyType.NoProxy,
            "http" => DnsForwarderRecordProxyType.Http,
            "socks5" => DnsForwarderRecordProxyType.Socks5,
            _ => Invalid(
                errors,
                field + ".proxy.type",
                "Must be default, none, http, or socks5.",
                DnsForwarderRecordProxyType.DefaultProxy
            ),
        };

        string? proxyAddress = null;
        ushort proxyPort = 0;
        if (proxyType is DnsForwarderRecordProxyType.Http or DnsForwarderRecordProxyType.Socks5)
        {
            proxyAddress = proxy?.Address?.Trim();
            if (string.IsNullOrEmpty(proxyAddress))
                errors.Add(field + ".proxy.address", FieldErrors.Required);

            proxyPort = (ushort)errors.Number(proxy?.Port, field + ".proxy.port", 1, ushort.MaxValue);
        }

        if (errors.Any)
            return null;

        string? username = proxy?.Username;

        return new DnsForwarderRecordData(
            protocol,
            address,
            body.DnssecValidation ?? false,
            proxyType,
            proxyAddress,
            proxyPort,
            username,
            proxy?.Password ?? KeptPassword(existing, proxyType, proxyAddress, proxyPort, username),
            priority
        );
    }

    /// <summary>
    /// The stored proxy password, kept only while the proxy it was given for is unchanged. Otherwise a caller who
    /// can edit the record but never saw the password could point the proxy at their own server and receive it.
    /// </summary>
    private static string? KeptPassword(
        DnsForwarderRecordData? existing,
        DnsForwarderRecordProxyType proxyType,
        string? proxyAddress,
        ushort proxyPort,
        string? username
    )
    {
        if ((existing is null) || string.IsNullOrEmpty(existing.ProxyPassword))
            return null;

        bool sameProxy = (existing.ProxyType == proxyType)
            && string.Equals(existing.ProxyAddress, proxyAddress, StringComparison.OrdinalIgnoreCase)
            && (existing.ProxyPort == proxyPort)
            && string.Equals(existing.ProxyUsername, username, StringComparison.Ordinal);

        return sameProxy ? existing.ProxyPassword : null;
    }

    private static T Invalid<T>(FieldErrors errors, string field, string message, T value)
    {
        errors.Add(field, message);
        return value;
    }

    private static AuthZoneType Invalid(FieldErrors errors, string field, string message)
    {
        errors.Add(field, message);
        return AuthZoneType.Unknown;
    }

    /// <summary>Refuses a field the zone type doesn't take.</summary>
    private static void NotFor(FieldErrors errors, bool given, string field, string types)
    {
        if (given)
            errors.Add(field, "Only " + types + " zones take this.");
    }
}
