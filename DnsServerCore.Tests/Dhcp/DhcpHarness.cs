using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using DnsServerCore.Auth;
using DnsServerCore.Dhcp;
using DnsServerCore.Dhcp.Options;
using DnsServerCore.Dns;
using DnsServerCore.Tests.Config;

namespace DnsServerCore.Tests.Dhcp;

/// <summary>
/// A DHCP server wired to a DNS server and an auth manager, neither of them listening, with scopes
/// that are never activated. Activating a scope binds UDP port 67, which needs root, and the
/// server's message dispatch is private, so this drives each scope's offer and lease methods in
/// the order the server calls them for DISCOVER and REQUEST.
/// </summary>
internal sealed class DhcpHarness : IAsyncDisposable
{
    public static readonly IPAddress ServerAddress = IPAddress.Parse("192.0.2.1");
    public static readonly IPAddress SubnetMask = IPAddress.Parse("255.255.255.0");

    private readonly ConfigFolder _folder;
    private readonly LogManager _log;
    private readonly AuthManager _auth;
    private readonly DhcpServer _dhcp;
    private readonly List<Scope> _scopes = [];

    public DhcpHarness()
    {
        _folder = new ConfigFolder();
        _log = new LogManager(false, _folder.Path);
        Dns = ServerConfigCompatibilityTests.NewServer(_folder, _log);
        _auth = new AuthManager(_folder.Path, _log);
        _dhcp = new DhcpServer(_folder.PathOf("scopes"), _log) { DnsServer = Dns, AuthManager = _auth };
    }

    public DnsServer Dns { get; }

    public Scope NewScope(string start, string end)
    {
        Scope scope = new("Test", false, IPAddress.Parse(start), IPAddress.Parse(end), SubnetMask, _log, _dhcp);
        _scopes.Add(scope);
        return scope;
    }

    public static DhcpMessage Discover(string mac, string? hostName = null, string? requested = null) =>
        Client(DhcpMessageType.Discover, mac, hostName, requested, serverIdentifier: null);

    /// <summary>A REQUEST in the selecting state, which accepts the offer of the address.</summary>
    public static DhcpMessage Request(string mac, IPAddress address, string? hostName = null) =>
        Client(DhcpMessageType.Request, mac, hostName, address.ToString(), ServerAddress);

    /// <summary>The OFFER for a DISCOVER, or null where the server sends nothing.</summary>
    public async Task<DhcpMessage?> OfferAsync(Scope scope, DhcpMessage discover)
    {
        Lease? offer = await scope.GetOfferAsync(discover);
        if (offer is null)
            return null;

        List<DhcpOption> options = await scope.GetOptionsAsync(discover, ServerAddress, ReservedHostName(scope, discover), Dns);
        return RoundTrip(DhcpMessage.CreateReply(discover, offer.Address, ServerAddress, null, null, options));
    }

    /// <summary>
    /// The ACK for a REQUEST that accepts an offer, or null where the server would send nothing or
    /// a NAK. The lease host name follows the server's rules: a reserved lease's name first, then
    /// the client FQDN the reply carries, then the client's host name option.
    /// </summary>
    public async Task<DhcpMessage?> AckAsync(Scope scope, DhcpMessage request)
    {
        Lease? lease = scope.GetExistingLeaseOrOffer(request);
        if (lease is null || request.RequestedIpAddress is null || !request.RequestedIpAddress.Address.Equals(lease.Address))
            return null;

        string? reservedHostName = ReservedHostName(scope, request);
        List<DhcpOption> options = await scope.GetOptionsAsync(request, ServerAddress, reservedHostName, Dns);

        if (string.IsNullOrWhiteSpace(scope.DomainName))
        {
            lease.SetHostName(request.HostName?.HostName);
        }
        else
        {
            string? domain = null;
            if (!string.IsNullOrWhiteSpace(reservedHostName))
                domain = DhcpServer.GetSanitizedHostName(reservedHostName) + "." + scope.DomainName;
            else if (options.OfType<ClientFullyQualifiedDomainNameOption>().FirstOrDefault() is { } fqdn)
                domain = fqdn.DomainName;
            else if (!string.IsNullOrWhiteSpace(request.HostName?.HostName))
                domain = DhcpServer.GetSanitizedHostName(request.HostName.HostName) + "." + scope.DomainName;

            if (!string.IsNullOrWhiteSpace(domain))
                lease.SetHostName(domain);
        }

        scope.CommitLease(lease);
        return RoundTrip(DhcpMessage.CreateReply(request, lease.Address, ServerAddress, null, null, options));
    }

    /// <summary>DISCOVER then REQUEST for the offered address, returning the leased address.</summary>
    public async Task<IPAddress?> LeaseAsync(Scope scope, string mac, string? hostName = null)
    {
        DhcpMessage? offer = await OfferAsync(scope, Discover(mac, hostName));
        if (offer is null)
            return null;

        DhcpMessage? ack = await AckAsync(scope, Request(mac, offer.YourClientIpAddress, hostName));
        return ack?.YourClientIpAddress;
    }

    public static T OptionOf<T>(DhcpMessage message) where T : DhcpOption => message.Options.OfType<T>().Single();

    public async ValueTask DisposeAsync()
    {
        foreach (Scope scope in _scopes)
            scope.Dispose();

        _dhcp.Dispose();
        _auth.Dispose();
        await Dns.DisposeAsync();
        await _log.DisposeAsync();
        _folder.Dispose();
    }

    private static string? ReservedHostName(Scope scope, DhcpMessage request) =>
        string.IsNullOrWhiteSpace(scope.DomainName) ? null : scope.GetReservedLease(request)?.HostName;

    private static DhcpMessage Client(
        DhcpMessageType type,
        string mac,
        string? hostName,
        string? requested,
        IPAddress? serverIdentifier
    )
    {
        List<DhcpOption> options = [new DhcpMessageTypeOption(type)];
        if (hostName is not null)
            options.Add(new HostNameOption(hostName));
        if (requested is not null)
            options.Add(new RequestedIpAddressOption(IPAddress.Parse(requested)));
        if (serverIdentifier is not null)
            options.Add(new ServerIdentifierOption(serverIdentifier));
        options.Add(DhcpOption.CreateEndOption());

        DhcpMessage message = new(
            DhcpMessageOpCode.BootRequest,
            DhcpMessageHardwareAddressType.Ethernet,
            [1, 2, 3, 4],
            [0, 0],
            DhcpMessageFlags.Broadcast,
            IPAddress.Any,
            IPAddress.Any,
            IPAddress.Any,
            IPAddress.Any,
            Lease.ParseHardwareAddress(mac),
            null,
            null,
            options
        );

        return RoundTrip(message);
    }

    /// <summary>Writes the message to bytes and parses it back, as it would cross the wire.</summary>
    private static DhcpMessage RoundTrip(DhcpMessage message)
    {
        using MemoryStream stream = new();
        message.WriteTo(stream);
        stream.Position = 0;
        return new DhcpMessage(stream);
    }
}
