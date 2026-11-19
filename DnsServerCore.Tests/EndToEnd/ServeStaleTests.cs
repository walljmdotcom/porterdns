using System.Collections.Generic;
using System.Net;
using System.Threading.Tasks;
using DnsServerCore.Tests.Blocking;
using TechnitiumLibrary.Net.Dns;
using TechnitiumLibrary.Net.Dns.ResourceRecords;
using Xunit;

namespace DnsServerCore.Tests.EndToEnd;

/// <summary>
/// An answer whose TTL ran out while the upstream stopped answering. Each test caches an answer with
/// a one-second TTL, waits for it to expire, then silences the upstream.
/// </summary>
public sealed class ServeStaleTests
{
    private const string Name = "stale.example";
    private const string Address = "198.51.100.30";
    private const uint StaleAnswerTtl = 7;

    /// <remarks>
    /// The forwarder timeout is the longest allowed, so the refresh is still waiting on the silent
    /// upstream when the stale answer goes out, however slow the machine.
    /// </remarks>
    [Fact]
    public async Task ExpiredAnswer_IsServedStaleWithTheConfiguredStaleTtl()
    {
        await using LoopbackServer harness = await StartWithExpiredAnswerAsync(forwarderTimeout: 10000);

        DnsDatagram response = await harness.QueryAsync(Name);

        Assert.Equal(DnsResponseCode.NoError, response.RCODE);
        Assert.Equal(IPAddress.Parse(Address), ResolutionTests.AddressOf(Assert.Single(response.Answer)));
        Assert.Equal(StaleAnswerTtl, response.Answer[0].TTL);
        await DnsRequest.WaitUntilAsync(
            () => harness.Upstream.QueriesFor(Name) >= 2,
            "the refresh to reach the upstream"
        );
    }

    [Fact]
    public async Task ExpiredAnswer_AfterTheRefreshFails_IsServedForTheResetTtlWithoutAskingTheUpstream()
    {
        await using LoopbackServer harness = await StartWithExpiredAnswerAsync(forwarderTimeout: 1000);
        uint resetTtl = harness.Server.CacheZoneManager.ServeStaleResetTtl;

        await harness.QueryAsync(Name);
        await DnsRequest.WaitUntilAsync(() => Cached(harness).WasExpiryReset, "the failed refresh to reset the expiry");

        int queriesAfterReset = harness.Upstream.QueriesFor(Name);
        DnsDatagram again = await harness.QueryAsync(Name);

        Assert.Equal(IPAddress.Parse(Address), ResolutionTests.AddressOf(Assert.Single(again.Answer)));
        Assert.InRange(again.Answer[0].TTL, StaleAnswerTtl + 1, resetTtl);
        Assert.Equal(queriesAfterReset, harness.Upstream.QueriesFor(Name));
    }

    [Fact]
    public async Task ExpiredAnswer_WithServeStaleOff_IsServerFailure()
    {
        await using LoopbackServer harness =
            await StartWithExpiredAnswerAsync(forwarderTimeout: 1000, serveStale: false);

        DnsDatagram response = await harness.QueryAsync(Name);

        Assert.Equal(DnsResponseCode.ServerFailure, response.RCODE);
        Assert.Empty(response.Answer);
    }

    private static DnsResourceRecord Cached(LoopbackServer harness)
    {
        List<DnsResourceRecord> records = [];
        harness.Server.CacheZoneManager.ListAllRecords(Name, records);
        return Assert.Single(records);
    }

    private static async Task<LoopbackServer> StartWithExpiredAnswerAsync(int forwarderTimeout, bool serveStale = true)
    {
        LoopbackServer harness = await LoopbackServer.StartAsync();
        try
        {
            harness.Server.ServeStale = serveStale;
            harness.Server.ServeStaleMaxWaitTime = 300;
            harness.Server.ForwarderTimeout = forwarderTimeout;
            harness.Server.ForwarderRetries = 1;
            harness.Server.CacheZoneManager.MinimumRecordTtl = 1;
            harness.Server.CacheZoneManager.ServeStaleAnswerTtl = StaleAnswerTtl;
            harness.Upstream.SetAddress(Name, Address, ttl: 1);

            DnsDatagram fresh = await harness.QueryAsync(Name);
            Assert.Equal(IPAddress.Parse(Address), ResolutionTests.AddressOf(Assert.Single(fresh.Answer)));

            DnsResourceRecord cached = Cached(harness);
            await DnsRequest.WaitUntilAsync(() => cached.IsStale, "the cached answer to expire");
            harness.Upstream.Silent = true;
            return harness;
        }
        catch
        {
            await harness.DisposeAsync();
            throw;
        }
    }
}
