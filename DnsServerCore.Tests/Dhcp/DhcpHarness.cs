using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using DnsServerCore.Auth;
using DnsServerCore.Data;
using DnsServerCore.Dhcp;
using DnsServerCore.Dhcp.Options;
using DnsServerCore.Dns;
using DnsServerCore.Tests.Config;
using Xunit;

namespace DnsServerCore.Tests.Dhcp;

/// <summary>
/// A DHCP server wired to a DNS server and an auth manager, none of them listening. Scopes turn on
/// through the server's own path against a fake network with one made-up interface, since binding UDP
/// port 67 needs root, and each request goes straight to the server's message processing as if it
/// had arrived on that interface.
/// </summary>
internal sealed class DhcpHarness : IAsyncDisposable
{
    public static readonly IPAddress ServerAddress = IPAddress.Parse("192.0.2.1");
    public static readonly IPAddress SubnetMask = IPAddress.Parse("255.255.255.0");

    /// <summary>A static address outside every test scope's network.</summary>
    public static readonly IPAddress RelayOnlyAddress = IPAddress.Parse("198.51.100.1");
    public const int InterfaceIndex = 7;

    private readonly ConfigFolder _folder;
    private readonly LogManager _log;
    private readonly AuthManager _auth;
    private readonly DhcpServer _dhcp;

    /// <summary>A harness whose auth manager holds the default groups and admin, in its own porter.db.</summary>
    public static async Task<DhcpHarness> CreateAsync()
    {
        DhcpHarness harness = new();
        try
        {
            DataStore data = await DataStore.OpenAsync(harness._folder.Path, TestContext.Current.CancellationToken);
            await harness._auth.OpenAsync(data.Porter, TestContext.Current.CancellationToken);
            return harness;
        }
        catch
        {
            await harness.DisposeAsync();
            throw;
        }
    }

    private DhcpHarness()
    {
        _folder = new ConfigFolder();
        _log = new LogManager(false, _folder.Path);
        Dns = ServerConfigCompatibilityTests.NewServer(_folder, _log);
        _auth = new AuthManager(_folder.Path, _log);
        _dhcp = new DhcpServer(_folder.PathOf("scopes"), _log)
        {
            DnsServer = Dns,
            AuthManager = _auth,
            Network = Network,
        };
    }

    public DnsServer Dns { get; }

    public FakeDhcpNetwork Network { get; } = new();

    public DhcpServer Server => _dhcp;

    /// <summary>
    /// A scope serving <see cref="InterfaceIndex"/> as <see cref="ServerAddress"/>, or, behind a
    /// relay, a scope on no particular interface, as the server sets one up when no local address
    /// is in its network.
    /// </summary>
    public async Task<Scope> NewScopeAsync(string start, string end, bool behindRelay = false)
    {
        Network.SetInterfaces(
            behindRelay
                ? FakeDhcpNetwork.Static(RelayOnlyAddress, InterfaceIndex)
                : FakeDhcpNetwork.Static(ServerAddress, InterfaceIndex)
        );

        Scope scope = await AddScopeAsync(
            _dhcp,
            () => new Scope("Test", true, IPAddress.Parse(start), IPAddress.Parse(end), SubnetMask, _log, _dhcp)
        );
        Assert.True(scope.Enabled, "The scope didn't turn on.");

        return scope;
    }

    /// <summary>
    /// Adds the scope <paramref name="make"/> builds to <paramref name="server"/>, which owns and disposes it from
    /// then on, and returns the server's scope.
    /// </summary>
    public static async Task<Scope> AddScopeAsync(DhcpServer server, Func<Scope> make)
    {
        Scope scope = make();
        await server.AddScopeAsync(scope);
        return server.GetScope(scope.Name);
    }

    /// <summary>
    /// The reply the server builds, after checking it serializes, or null where it sends nothing.
    /// The request arrives the way a client sends it: relayed to the server when it has a relay
    /// agent address, unicast from its own address when it has one, and broadcast otherwise.
    /// </summary>
    public Task<DhcpMessage?> ReplyAsync(DhcpMessage request, int interfaceIndex = InterfaceIndex) =>
        ReplyAsync(_dhcp, request, interfaceIndex);

    /// <summary><see cref="ReplyAsync(DhcpMessage, int)"/> from any server, such as a web service's.</summary>
    public static async Task<DhcpMessage?> ReplyAsync(
        DhcpServer server,
        DhcpMessage request,
        int interfaceIndex = InterfaceIndex
    )
    {
        (IPEndPoint remote, IPAddress destination) = request switch
        {
            _ when !request.RelayAgentIpAddress.Equals(IPAddress.Any) => (new IPEndPoint(request.RelayAgentIpAddress, 67), ServerAddress),
            _ when !request.ClientIpAddress.Equals(IPAddress.Any) => (new IPEndPoint(request.ClientIpAddress, 68), ServerAddress),
            _ => (new IPEndPoint(IPAddress.Any, 68), IPAddress.Broadcast),
        };

        DhcpMessage? reply = await server.ProcessDhcpMessageAsync(request, remote, destination, interfaceIndex);
        if (reply is not null)
        {
            using MemoryStream stream = new();
            reply.WriteTo(stream);
        }

        return reply;
    }

    /// <summary>The reply as the client reads it off the wire, or null where the server sends nothing.</summary>
    public Task<DhcpMessage?> ExchangeAsync(DhcpMessage request, int interfaceIndex = InterfaceIndex) =>
        ExchangeAsync(_dhcp, request, interfaceIndex);

    public static async Task<DhcpMessage?> ExchangeAsync(
        DhcpServer server,
        DhcpMessage request,
        int interfaceIndex = InterfaceIndex
    ) =>
        await ReplyAsync(server, request, interfaceIndex) is { } reply ? RoundTrip(reply) : null;

    /// <summary>The OFFER for a DISCOVER, or null where the server offers nothing.</summary>
    public Task<DhcpMessage?> OfferAsync(DhcpMessage discover) => OfferAsync(_dhcp, discover);

    public static async Task<DhcpMessage?> OfferAsync(DhcpServer server, DhcpMessage discover) =>
        await ExchangeAsync(server, discover) is { } reply && reply.DhcpMessageType.Type == DhcpMessageType.Offer
            ? reply
            : null;

    /// <summary>DISCOVER then REQUEST for the offered address, returning the address the ACK leases.</summary>
    public Task<IPAddress?> LeaseAsync(string mac, string? hostName = null) => LeaseAsync(_dhcp, mac, hostName);

    public static async Task<IPAddress?> LeaseAsync(DhcpServer server, string mac, string? hostName = null)
    {
        DhcpMessage? offer = await OfferAsync(server, Discover(mac, hostName));
        if (offer is null)
            return null;

        DhcpMessage? ack = await ExchangeAsync(server, Request(mac, offer.YourClientIpAddress, hostName));
        return ack?.DhcpMessageType.Type == DhcpMessageType.Ack ? ack.YourClientIpAddress : null;
    }

    public static DhcpMessage Discover(string mac, string? hostName = null, string? requested = null, IEnumerable<DhcpOption>? options = null) =>
        Client(DhcpMessageType.Discover, mac, [.. HostName(hostName), .. Requested(requested), .. options ?? []]);

    /// <summary>A REQUEST in the selecting state, which accepts this server's offer of the address.</summary>
    public static DhcpMessage Request(string mac, IPAddress address, string? hostName = null, IEnumerable<DhcpOption>? options = null) =>
        Client(
            DhcpMessageType.Request,
            mac,
            [.. HostName(hostName), new RequestedIpAddressOption(address), new ServerIdentifierOption(ServerAddress), .. options ?? []]
        );

    public static DhcpMessage Release(string mac, IPAddress address) =>
        Client(DhcpMessageType.Release, mac, [new ServerIdentifierOption(ServerAddress)], clientAddress: address);

    public static DhcpMessage Decline(string mac, IPAddress address) =>
        Client(DhcpMessageType.Decline, mac, [new RequestedIpAddressOption(address), new ServerIdentifierOption(ServerAddress)]);

    /// <summary>
    /// A client message carrying the message type, then <paramref name="options"/>, as it reads off
    /// the wire. The broadcast flag is set and the transaction ID is fixed.
    /// </summary>
    public static DhcpMessage Client(
        DhcpMessageType type,
        string mac,
        IEnumerable<DhcpOption> options,
        IPAddress? clientAddress = null,
        IPAddress? relayAgent = null,
        string? serverHostName = null,
        string? bootFileName = null
    )
    {
        DhcpMessage message = new(
            DhcpMessageOpCode.BootRequest,
            DhcpMessageHardwareAddressType.Ethernet,
            [1, 2, 3, 4],
            [0, 0],
            DhcpMessageFlags.Broadcast,
            clientAddress ?? IPAddress.Any,
            IPAddress.Any,
            IPAddress.Any,
            relayAgent ?? IPAddress.Any,
            Lease.ParseHardwareAddress(mac),
            serverHostName,
            bootFileName,
            [new DhcpMessageTypeOption(type), .. options, DhcpOption.CreateEndOption()]
        );

        return RoundTrip(message);
    }

    public static T OptionOf<T>(DhcpMessage message) where T : DhcpOption => message.Options.OfType<T>().Single();

    public async ValueTask DisposeAsync()
    {
        _dhcp.Dispose();
        await _auth.DisposeAsync();
        await Dns.DisposeAsync();
        await _log.DisposeAsync();
        _folder.Dispose();
    }

    private static IEnumerable<DhcpOption> HostName(string? hostName) =>
        hostName is null ? [] : [new HostNameOption(hostName)];

    private static IEnumerable<DhcpOption> Requested(string? address) =>
        address is null ? [] : [new RequestedIpAddressOption(IPAddress.Parse(address))];

    /// <summary>Writes the message to bytes and parses it back, as it would cross the wire.</summary>
    private static DhcpMessage RoundTrip(DhcpMessage message)
    {
        using MemoryStream stream = new();
        message.WriteTo(stream);
        stream.Position = 0;
        return new DhcpMessage(stream);
    }
}
