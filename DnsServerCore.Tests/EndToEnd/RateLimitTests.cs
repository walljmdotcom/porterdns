using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Threading.Tasks;
using DnsServerCore.Dns;
using DnsServerCore.Tests.Blocking;
using TechnitiumLibrary.Net.Dns;
using TechnitiumLibrary.Net.Dns.EDnsOptions;
using TechnitiumLibrary.Net.Dns.ResourceRecords;
using Xunit;

namespace DnsServerCore.Tests.EndToEnd;

/// <summary>
/// Queries-per-minute limits on UDP. The server samples query counts every 10 seconds, so each test
/// sends enough queries to cross the limit and then waits for a sample to mark the client.
/// </summary>
public sealed class RateLimitTests : IClassFixture<RateLimitTests.Running>
{
    private const string Zone = "limits.example";
    private const string Name = "host." + Zone;

    // Two minutes of samples, so a minute rolling over mid-test still counts the earlier queries.
    private const int SampleMinutes = 2;
    private const int Limit = 3;
    private const int QueriesToCross = Limit * SampleMinutes + 2;

    private static readonly TimeSpan ReplyTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan DropWait = TimeSpan.FromSeconds(3);

    private readonly LoopbackServer _harness;

    public RateLimitTests(Running running)
    {
        _harness = running.Harness;
    }

    private DnsServer Server => _harness.Server;

    [Fact]
    public async Task OverTheLimit_WithFullTruncation_GetsAnEmptyTruncatedAnswer()
    {
        IPAddress client = IPAddress.Parse("192.0.2.101");
        await CrossTheLimitAsync(client, truncationPercentage: 100);

        DnsDatagram? response = await _harness.SendUdpAsync(Name, client, ReplyTimeout);

        Assert.NotNull(response);
        Assert.True(response.Truncation);
        Assert.Empty(response.Answer);
    }

    [Fact]
    public async Task OverTheLimit_WithNoTruncation_IsDropped()
    {
        IPAddress client = IPAddress.Parse("192.0.2.102");
        await CrossTheLimitAsync(client, truncationPercentage: 0);

        DnsDatagram? dropped = await _harness.SendUdpAsync(Name, client, DropWait);
        DnsDatagram? other = await _harness.SendUdpAsync(Name, IPAddress.Parse("192.0.2.103"), ReplyTimeout);

        Assert.Null(dropped);
        Assert.NotNull(other);
        Assert.False(other.Truncation);
        Assert.Single(other.Answer);
    }

    [Fact]
    public async Task UnderTheLimit_IsAnswered()
    {
        IPAddress client = IPAddress.Parse("192.0.2.104");
        SetLimits(truncationPercentage: 100);

        DnsDatagram? response = await _harness.SendUdpAsync(Name, client, ReplyTimeout);

        Assert.NotNull(response);
        Assert.False(response.Truncation);
        Assert.Single(response.Answer);
        Assert.False(Server.HasQpmLimitExceeded(client, DnsTransportProtocol.Udp));
    }

    /// <summary>
    /// A network's limit counts the queries of every address in it: two addresses each under a /24 or /64 limit on
    /// their own put their network over it together.
    /// </summary>
    [Fact]
    public async Task ANetworksLimit_CountsEveryAddressInIt()
    {
        IPAddress[] clients =
        [
            IPAddress.Parse("198.51.100.1"), IPAddress.Parse("198.51.100.2"),
            IPAddress.Parse("2001:db8:1::1"), IPAddress.Parse("2001:db8:1::2"),
        ];

        // Over the sample, each address alone averages under the limit, and each pair averages over it.
        const int EachSends = (Limit * SampleMinutes / 2) + 1;
        foreach (IPAddress client in clients)
        {
            for (int i = 0; i < EachSends; i++)
            {
                DnsDatagram? response = await _harness.SendUdpAsync(Question(client), ReplyTimeout);
                Assert.NotNull(response);
                Assert.False(response.Truncation);
            }
        }

        // Put back every setting, since the other tests here share the server and a network over its limit.
        int sampleMinutes = Server.QpmLimitSampleMinutes;
        int truncation = Server.QpmLimitUdpTruncationPercentage;
        IReadOnlyDictionary<int, (int, int)> ipv4Limits = Server.QpmPrefixLimitsIPv4;
        IReadOnlyDictionary<int, (int, int)> ipv6Limits = Server.QpmPrefixLimitsIPv6;
        try
        {
            Server.QpmLimitSampleMinutes = SampleMinutes;
            Server.QpmLimitUdpTruncationPercentage = 100;
            Server.QpmPrefixLimitsIPv4 = new Dictionary<int, (int, int)> { [24] = (Limit, Limit) };
            Server.QpmPrefixLimitsIPv6 = new Dictionary<int, (int, int)> { [64] = (Limit, Limit) };

            await DnsRequest.WaitUntilAsync(
                () => Server.HasQpmLimitExceeded(clients[0], DnsTransportProtocol.Udp)
                    && Server.HasQpmLimitExceeded(clients[2], DnsTransportProtocol.Udp),
                "the server to mark 198.51.100.0/24 and 2001:db8:1::/64 as over their limits"
            );
        }
        finally
        {
            Server.QpmLimitSampleMinutes = sampleMinutes;
            Server.QpmLimitUdpTruncationPercentage = truncation;
            Server.QpmPrefixLimitsIPv4 = ipv4Limits;
            Server.QpmPrefixLimitsIPv6 = ipv6Limits;
        }
    }

    /// <summary>A query whose client subnet option names the whole address, a /32 or a /128.</summary>
    private static DnsDatagram Question(IPAddress client) =>
        new(
            DnsRequest.RandomId(),
            false,
            DnsOpcode.StandardQuery,
            false,
            false,
            true,
            false,
            false,
            false,
            DnsResponseCode.NoError,
            [new DnsQuestionRecord(Name, DnsResourceRecordType.A, DnsClass.IN)],
            null,
            null,
            null,
            1232,
            EDnsHeaderFlags.None,
            EDnsClientSubnetOptionData.GetEDnsClientSubnetOption(
                (byte)(client.AddressFamily == AddressFamily.InterNetwork ? 32 : 128),
                0,
                client
            )
        );

    private async Task CrossTheLimitAsync(IPAddress client, int truncationPercentage)
    {
        for (int i = 0; i < QueriesToCross; i++)
        {
            DnsDatagram? response = await _harness.SendUdpAsync(Name, client, ReplyTimeout);
            Assert.NotNull(response);
            Assert.False(response.Truncation);
        }

        // Setting the limits samples again a second later, instead of on the 10-second cycle.
        SetLimits(truncationPercentage);

        await DnsRequest.WaitUntilAsync(
            () => Server.HasQpmLimitExceeded(client, DnsTransportProtocol.Udp),
            "the server to mark " + client + " as over its limit"
        );
    }

    private void SetLimits(int truncationPercentage)
    {
        Server.QpmLimitSampleMinutes = SampleMinutes;
        Server.QpmLimitUdpTruncationPercentage = truncationPercentage;
        Server.QpmPrefixLimitsIPv4 = new Dictionary<int, (int, int)> { [32] = (Limit, Limit) };
    }

    public sealed class Running : IAsyncLifetime
    {
        private LoopbackServer? _harness;

        internal LoopbackServer Harness => _harness ?? throw new InvalidOperationException("Not initialized.");

        public async ValueTask InitializeAsync()
        {
            _harness = await LoopbackServer.StartAsync();

            _harness.AddZone(Zone, Name, "192.168.2.10");
        }

        public async ValueTask DisposeAsync()
        {
            if (_harness is not null)
                await _harness.DisposeAsync();
        }
    }
}
