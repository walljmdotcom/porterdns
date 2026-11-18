using System;
using System.Collections.Generic;
using System.Net;
using System.Threading.Tasks;
using DnsServerCore.Dns;
using DnsServerCore.Tests.Blocking;
using TechnitiumLibrary.Net.Dns;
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
