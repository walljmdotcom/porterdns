using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using DnsServerCore.Dns;
using TechnitiumLibrary.Net;
using TechnitiumLibrary.Net.Dns;
using TechnitiumLibrary.Net.Dns.EDnsOptions;
using TechnitiumLibrary.Net.Dns.ResourceRecords;
using Xunit;

namespace DnsServerCore.Tests.EndToEnd;

/// <summary>
/// A DNS server listening on loopback ports the OS picked, forwarding to a <see cref="FakeUpstream"/>.
/// </summary>
/// <remarks>
/// The server treats every loopback address as exempt from rate limits, so tests that need another
/// client address send an EDNS client subnet option with a /32 prefix. The server takes that address
/// as the client's when the packet comes from its reverse proxy list, which here is 127.0.0.0/8.
/// DNSSEC validation is off, because the fake upstream serves unsigned answers for names whose
/// parents it does not know.
/// </remarks>
internal sealed class LoopbackServer : IAsyncDisposable
{
    public static readonly NetworkAddress ClientNetwork = NetworkAddress.Parse("192.0.2.0/24");

    private const int StartAttempts = 5;

    private readonly ConfigFolder _folder;
    private readonly LogManager _log;

    private LoopbackServer(
        ConfigFolder folder,
        LogManager log,
        FakeUpstream upstream,
        DnsServer server,
        IReadOnlyList<IPEndPoint> endPoints
    )
    {
        _folder = folder;
        _log = log;
        Upstream = upstream;
        Server = server;
        EndPoints = endPoints;
    }

    public FakeUpstream Upstream { get; }

    public DnsServer Server { get; }

    public ConfigFolder Folder => _folder;

    /// <summary>The end points the server listens on, each on UDP and TCP.</summary>
    public IReadOnlyList<IPEndPoint> EndPoints { get; }

    public static async Task<LoopbackServer> StartAsync(int endPointCount = 1)
    {
        ConfigFolder folder = new();
        LogManager log = new(false, folder.Path);
        FakeUpstream upstream = new();

        string dohwww = folder.PathOf("dohwww");
        Directory.CreateDirectory(dohwww);

        for (int attempt = 1; ; attempt++)
        {
            List<IPEndPoint> endPoints = [];
            for (int i = 0; i < endPointCount; i++)
                endPoints.Add(new IPEndPoint(IPAddress.Loopback, LoopbackPorts.Free()));

            DnsServer server = new(folder.Path, dohwww, endPoints, log, "porter-e2e");
            Configure(server, upstream);

            try
            {
                await server.StartAsync(throwIfBindFails: true);
                return new LoopbackServer(folder, log, upstream, server, endPoints);
            }
            catch (SocketException) when (attempt < StartAttempts)
            {
                // Another socket took a picked port between the check and the bind.
                await server.DisposeAsync();
            }
        }
    }

    /// <summary>Creates a primary zone holding one A record.</summary>
    public void AddZone(string zone, string name, string address) => AddZone(Server, zone, name, address);

    /// <summary>Creates a primary zone holding one A record on any server.</summary>
    public static void AddZone(DnsServer server, string zone, string name, string address)
    {
        DnsARecordData data = new(IPAddress.Parse(address));
        DnsResourceRecord record = new(name, DnsResourceRecordType.A, DnsClass.IN, 300, data);

        server.AuthZoneManager.CreatePrimaryZone(zone);
        server.AuthZoneManager.SetRecord(zone, record);
    }

    public DnsClient ClientFor(
        DnsTransportProtocol protocol = DnsTransportProtocol.Udp,
        IPAddress? client = null,
        IPEndPoint? endPoint = null
    ) =>
        new(new NameServerAddress(endPoint ?? EndPoints[0], protocol))
        {
            Timeout = 10000,
            Retries = 1,
            EDnsClientSubnet = client is null ? null : new NetworkAddress(client, 32),
        };

    public Task<DnsDatagram> QueryAsync(
        string name,
        DnsResourceRecordType type = DnsResourceRecordType.A,
        DnsTransportProtocol protocol = DnsTransportProtocol.Udp,
        IPAddress? client = null,
        IPEndPoint? endPoint = null
    ) => ClientFor(protocol, client, endPoint).ResolveAsync(name, type, TestContext.Current.CancellationToken);

    /// <summary>
    /// Sends one UDP packet and waits for one reply. Unlike <see cref="DnsClient"/>, this neither
    /// retries nor follows a truncated answer over TCP, so it shows a dropped or truncated reply.
    /// </summary>
    public Task<DnsDatagram?> SendUdpAsync(string name, IPAddress client, TimeSpan timeout) =>
        SendUdpAsync(EndPoints[0], Question(name, client), timeout);

    /// <inheritdoc cref="SendUdpAsync(string, IPAddress, TimeSpan)"/>
    public Task<DnsDatagram?> SendUdpAsync(DnsDatagram request, TimeSpan timeout) =>
        SendUdpAsync(EndPoints[0], request, timeout);

    /// <summary>
    /// A recursive A query for <paramref name="name"/> whose EDNS client subnet option names
    /// <paramref name="client"/> as a /32, so a server that believes the option takes it as the client.
    /// </summary>
    public static DnsDatagram Question(string name, IPAddress client) =>
        new(
            (ushort)System.Security.Cryptography.RandomNumberGenerator.GetInt32(1, ushort.MaxValue),
            false,
            DnsOpcode.StandardQuery,
            false,
            false,
            true,
            false,
            false,
            false,
            DnsResponseCode.NoError,
            [new DnsQuestionRecord(name, DnsResourceRecordType.A, DnsClass.IN)],
            null,
            null,
            null,
            1232,
            EDnsHeaderFlags.None,
            EDnsClientSubnetOptionData.GetEDnsClientSubnetOption(32, 0, client)
        );

    /// <summary>
    /// Sends one UDP packet to <paramref name="server"/> and waits for one reply, or returns null when none comes
    /// within <paramref name="timeout"/>.
    /// </summary>
    public static async Task<DnsDatagram?> SendUdpAsync(IPEndPoint server, DnsDatagram request, TimeSpan timeout)
    {
        byte[] bytes;
        using (MemoryStream stream = new())
        {
            request.WriteTo(stream);
            bytes = stream.ToArray();
        }

        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        using UdpClient udp = new(new IPEndPoint(IPAddress.Loopback, 0));
        await udp.SendAsync(bytes, server, cancellationToken);

        using CancellationTokenSource wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        wait.CancelAfter(timeout);
        while (true)
        {
            UdpReceiveResult received;
            try
            {
                received = await udp.ReceiveAsync(wait.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return null;
            }

            DnsDatagram response = DnsDatagram.ReadFrom(new MemoryStream(received.Buffer));
            if (response.Identifier == request.Identifier)
                return response;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await Server.DisposeAsync();
        await Upstream.DisposeAsync();
        await _log.DisposeAsync();
        _folder.Dispose();
    }

    private static void Configure(DnsServer server, FakeUpstream upstream)
    {
        server.Forwarders = [new NameServerAddress(upstream.EndPoint, DnsTransportProtocol.Udp)];
        server.Recursion = DnsServerRecursion.UseSpecifiedNetworkACL;
        server.RecursionNetworkACL = [new NetworkAccessControl(ClientNetwork)];
        server.DnssecValidation = false;
        server.SaveCacheToDisk = false;
        server.ClientTimeout = 10000;
        server.EnableEDnsClientSubnetSourceAddress = true;
        server.DnsReverseProxyNetworkACL = [NetworkAccessControl.Parse("127.0.0.0/8")];
    }
}
