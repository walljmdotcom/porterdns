#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Net;
using System.Net.Mail;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using DnsServerCore.Dns;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using TechnitiumLibrary.Net;
using TechnitiumLibrary.Net.Dns;

namespace DnsServerCore.Api;

/// <param name="ResponsiblePerson">The address new zones' SOA names, or null for hostadmin at the server name.</param>
internal sealed record ZoneDefaultsResponse(
    uint NsTtl,
    uint SoaTtl,
    string? ResponsiblePerson,
    uint MinimumRefreshSeconds,
    uint MinimumRetrySeconds
);

/// <param name="Ipv6">whenAvailable, prefer, or off.</param>
internal sealed record ServerSettingsResponse(
    string ServerName,
    IReadOnlyList<string> ListenAddresses,
    string Ipv6,
    int UdpPayloadSize,
    uint DefaultRecordTtl,
    ZoneDefaultsResponse ZoneDefaults,
    IReadOnlyList<string> TransferAllowedFrom,
    IReadOnlyList<string> NotifyAllowedFrom
);

internal sealed record ZoneDefaultsRequest(
    long? NsTtl,
    long? SoaTtl,
    string? ResponsiblePerson,
    long? MinimumRefreshSeconds,
    long? MinimumRetrySeconds
);

internal sealed record ServerSettingsRequest(
    string? ServerName,
    IReadOnlyList<string?>? ListenAddresses,
    string? Ipv6,
    int? UdpPayloadSize,
    long? DefaultRecordTtl,
    ZoneDefaultsRequest? ZoneDefaults,
    IReadOnlyList<string?>? TransferAllowedFrom,
    IReadOnlyList<string?>? NotifyAllowedFrom
);

/// <summary>
/// /api/v1/settings/server: the server's name, where it listens for DNS, and defaults for new zones. A change to the
/// listen addresses restarts the DNS listeners after the response, and is refused with 409 <c>port-in-use</c>,
/// changing nothing, when a new address can't be bound.
/// </summary>
internal sealed class ServerSettingsEndpoints
{
    private const int DefaultDnsPort = 53;
    private const int DotPort = 853;
    private const int MaxLength = 255;

    private readonly SettingsStore _store;

    private ServerSettingsEndpoints(SettingsStore store)
    {
        _store = store;
    }

    public static void Map(RouteGroupBuilder settings, SettingsStore store)
    {
        ServerSettingsEndpoints endpoints = new(store);
        settings.MapGet("/server", endpoints.Get);
        settings.MapPut("/server", endpoints.ReplaceAsync);
    }

    private IResult Get() => ApiJson.Ok(Describe(_store.Server));

    private async Task<IResult> ReplaceAsync(HttpContext context, CancellationToken cancellationToken)
    {
        ServerSettingsRequest body = await ApiJson.ReadBodyAsync<ServerSettingsRequest>(
            context.Request,
            cancellationToken
        );

        lock (_store.Lock)
        {
            FieldErrors errors = new();
            string serverName = ReadServerName(body.ServerName, errors);
            List<IPEndPoint> listen = ReadListenAddresses(body.ListenAddresses, errors);

            IPv6Mode ipv6 = body.Ipv6 switch
            {
                "whenAvailable" => IPv6Mode.Enabled,
                "prefer" => IPv6Mode.Preferred,
                "off" => IPv6Mode.Disabled,
                _ => InvalidIpv6(body.Ipv6, errors),
            };

            int udpPayloadSize = errors.Number(body.UdpPayloadSize, "udpPayloadSize", 512, 4096);
            uint defaultRecordTtl = errors.Ttl(body.DefaultRecordTtl, "defaultRecordTtl");
            List<NetworkAddress> transferAllowedFrom = errors.Networks(
                body.TransferAllowedFrom,
                "transferAllowedFrom"
            );
            List<NetworkAddress> notifyAllowedFrom = errors.Networks(body.NotifyAllowedFrom, "notifyAllowedFrom");

            ZoneDefaultsRequest zoneDefaults = body.ZoneDefaults ?? new(null, null, null, null, null);
            if (body.ZoneDefaults is null)
                errors.Add("zoneDefaults", FieldErrors.Required);

            uint nsTtl = errors.Ttl(zoneDefaults.NsTtl, "zoneDefaults.nsTtl");
            uint soaTtl = errors.Ttl(zoneDefaults.SoaTtl, "zoneDefaults.soaTtl");
            MailAddress? responsiblePerson = ReadResponsiblePerson(zoneDefaults.ResponsiblePerson, errors);
            uint minimumRefresh = errors.Ttl(zoneDefaults.MinimumRefreshSeconds, "zoneDefaults.minimumRefreshSeconds");
            uint minimumRetry = errors.Ttl(zoneDefaults.MinimumRetrySeconds, "zoneDefaults.minimumRetrySeconds");

            if (errors.Any)
                return errors.ToProblem();

            DnsServer server = _store.Server;
            bool listenChanged = !SameEndPoints(server.LocalEndPoints, listen);
            if (listenChanged && (FirstUnavailable(listen, server.LocalEndPoints) is IPEndPoint taken))
            {
                string message = "Porter can't listen on " + taken
                    + ". Another program holds it, or the address isn't on this host.";
                return ApiProblem.PortInUse(
                    message,
                    new Dictionary<string, string[]> { ["listenAddresses"] = [message] }
                );
            }

            bool nameChanged = !string.Equals(server.ServerDomain, serverName, StringComparison.Ordinal);
            server.ServerDomain = serverName;
            server.LocalEndPoints = listen;
            server.IPv6Mode = ipv6;
            server.UdpPayloadSize = (ushort)udpPayloadSize;
            server.AuthZoneManager.DefaultRecordTtl = defaultRecordTtl;
            server.AuthZoneManager.DefaultNsRecordTtl = nsTtl;
            server.AuthZoneManager.DefaultSoaRecordTtl = soaTtl;
            server.AuthZoneManager.MinSoaRefresh = minimumRefresh;
            server.AuthZoneManager.MinSoaRetry = minimumRetry;
            server.DefaultResponsiblePerson = responsiblePerson;
            server.ZoneTransferAllowedNetworks = transferAllowedFrom;
            server.NotifyAllowedNetworks = notifyAllowedFrom;

            _store.Host.DnsSettingsChanged(nameChanged);
            _store.Saved(context, "Server");

            if (listenChanged)
                _store.Host.RestartDnsService();

            return ApiJson.Ok(Describe(server));
        }
    }

    private static ServerSettingsResponse Describe(DnsServer server) =>
        new(
            server.ServerDomain,
            [.. server.LocalEndPoints.Select(static endPoint => endPoint.ToString())],
            server.IPv6Mode switch
            {
                IPv6Mode.Preferred => "prefer",
                IPv6Mode.Disabled => "off",
                _ => "whenAvailable",
            },
            server.UdpPayloadSize,
            server.AuthZoneManager.DefaultRecordTtl,
            new ZoneDefaultsResponse(
                server.AuthZoneManager.DefaultNsRecordTtl,
                server.AuthZoneManager.DefaultSoaRecordTtl,
                server.DefaultResponsiblePerson?.Address,
                server.AuthZoneManager.MinSoaRefresh,
                server.AuthZoneManager.MinSoaRetry
            ),
            [.. (server.ZoneTransferAllowedNetworks ?? []).Select(static network => network.ToString())],
            [.. (server.NotifyAllowedNetworks ?? []).Select(static network => network.ToString())]
        );

    private static IPv6Mode InvalidIpv6(string? value, FieldErrors errors)
    {
        errors.Add("ipv6", value is null ? FieldErrors.Required : "Must be whenAvailable, prefer, or off.");
        return IPv6Mode.Enabled;
    }

    /// <summary>A domain name, in punycode and lowercase, without the trailing dot. Not an IP address.</summary>
    private static string ReadServerName(string? value, FieldErrors errors)
    {
        string name = (value ?? "").Trim().TrimEnd('.');
        if (name.Length == 0)
        {
            errors.Add("serverName", FieldErrors.Required);
            return name;
        }

        if ((name.Length > MaxLength) || IPAddress.TryParse(name, out _) || !TryAscii(name, out string ascii)
            || !DnsClient.IsDomainNameValid(ascii))
        {
            errors.Add("serverName", "Enter a domain name, such as dns.home.");
            return name;
        }

        return ascii.ToLowerInvariant();
    }

    private static bool TryAscii(string name, out string ascii)
    {
        try
        {
            ascii = DnsClient.IsDomainNameUnicode(name) ? DnsClient.ConvertDomainNameToAscii(name) : name;
            return true;
        }
        catch (ArgumentException)
        {
            ascii = name;
            return false;
        }
    }

    private static MailAddress? ReadResponsiblePerson(string? value, FieldErrors errors)
    {
        string text = (value ?? "").Trim();
        if (text.Length == 0)
            return null;

        if ((text.Length <= MaxLength) && MailAddress.TryCreate(text, out MailAddress? address)
            && (address.DisplayName.Length == 0))
        {
            return address;
        }

        errors.Add("zoneDefaults.responsiblePerson", "Enter an email address, such as hostadmin@home.");
        return null;
    }

    /// <summary>
    /// End points such as <c>192.168.1.2</c>, <c>192.168.1.2:5353</c>, <c>[::]:53</c>, or <c>192.168.1.2%eth0:53</c>.
    /// Without a port, 53. Duplicates are dropped.
    /// </summary>
    private static List<IPEndPoint> ReadListenAddresses(IReadOnlyList<string?>? values, FieldErrors errors)
    {
        const string Field = "listenAddresses";
        List<IPEndPoint> endPoints = errors.List<IPEndPoint>(
            values,
            Field,
            TryParseEndPoint,
            "isn't an address with an optional port, such as 192.168.1.2:53."
        );
        if (errors.Has(Field))
            return endPoints;

        if (endPoints.Count == 0)
            errors.Add(Field, "List at least one address. With none, the server answers no one.");

        foreach (IPEndPoint endPoint in endPoints)
        {
            if (endPoint.Port == DotPort)
                errors.Add(Field, "Port 853 is for DNS over TLS. Pick another port for " + endPoint + ".");
        }

        List<IPEndPoint> unique = [];
        foreach (IPEndPoint endPoint in endPoints)
        {
            if (!unique.Contains(endPoint))
                unique.Add(endPoint);
        }

        return unique;
    }

    private static bool TryParseEndPoint(string text, [NotNullWhen(true)] out IPEndPoint? endPoint)
    {
        endPoint = null;
        bool bracketed = text.StartsWith('[');
        bool hasPort = bracketed ? !text.EndsWith(']') : (text.Count(static c => c == ':') == 1);

        InterfaceEndPoint parsed;
        try
        {
            if (!InterfaceEndPoint.TryParse(text, out parsed))
                return false;
        }
        catch (ArgumentOutOfRangeException)
        {
            return false;
        }

        if (hasPort && (parsed.Port == 0))
            return false;

        if (!hasPort)
            parsed.Port = DefaultDnsPort;

        endPoint = parsed.InterfaceName is null ? new IPEndPoint(parsed.Address, parsed.Port) : parsed;
        return true;
    }

    private static bool SameEndPoints(IReadOnlyList<IPEndPoint> current, List<IPEndPoint> requested) =>
        (current.Count == requested.Count) && requested.All(current.Contains);

    /// <summary>
    /// The first requested end point the server doesn't hold now and can't bind, on UDP or TCP. An end point that
    /// shares a port with one the server holds, at the same address or under a wildcard, isn't tried, since the
    /// server's own socket would refuse the bind until the restart releases it.
    /// </summary>
    private static IPEndPoint? FirstUnavailable(List<IPEndPoint> requested, IReadOnlyList<IPEndPoint> current)
    {
        foreach (IPEndPoint endPoint in requested)
        {
            if (endPoint is InterfaceEndPoint { InterfaceName: not null })
                continue;

            if (current.Any(held => Overlaps(held, endPoint)))
                continue;

            if (!CanBind(endPoint, SocketType.Dgram, ProtocolType.Udp)
                || !CanBind(endPoint, SocketType.Stream, ProtocolType.Tcp))
            {
                return endPoint;
            }
        }

        return null;
    }

    private static bool Overlaps(IPEndPoint held, IPEndPoint wanted)
    {
        if (held.Port != wanted.Port)
            return false;

        if (held.Address.Equals(wanted.Address))
            return true;

        return IsWildcard(held.Address) || IsWildcard(wanted.Address);
    }

    private static bool IsWildcard(IPAddress address) =>
        address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any);

    private static bool CanBind(IPEndPoint endPoint, SocketType socketType, ProtocolType protocolType)
    {
        try
        {
            using Socket socket = new(endPoint.AddressFamily, socketType, protocolType);

            // The server's TCP listener reuses addresses on Unix, so a closing connection doesn't block it either.
            if ((protocolType == ProtocolType.Tcp) && !OperatingSystem.IsWindows())
                socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);

            if (endPoint.AddressFamily == AddressFamily.InterNetworkV6)
                socket.DualMode = false;

            socket.Bind(endPoint);
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
    }
}
