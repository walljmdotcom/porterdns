using System;
using System.Collections.Generic;
using System.Net;
using System.Threading.Tasks;
using DnsServerCore.Tests.Blocking;
using TechnitiumLibrary.Net.Dns;
using TechnitiumLibrary.Net.Dns.ResourceRecords;
using Xunit;

namespace DnsServerCore.Tests.EndToEnd;

/// <summary>
/// A cached answer read when its remaining TTL is at or under the prefetch trigger (9 seconds by
/// default) is served from the cache and refreshed from the upstream in the background.
/// </summary>
public sealed class CachePrefetchTests : IClassFixture<CachePrefetchTests.Running>
{
    private readonly LoopbackServer _harness;

    public CachePrefetchTests(Running running)
    {
        _harness = running.Harness;
    }

    private FakeUpstream Upstream => _harness.Upstream;

    [Fact]
    public async Task AnswerInsideTheTriggerWindow_IsServedThenRefreshedInTheBackground()
    {
        const string name = "near-expiry.prefetch.example";
        IPAddress before = IPAddress.Parse("198.51.100.20");
        IPAddress after = IPAddress.Parse("198.51.100.21");
        Upstream.SetAddress(name, before.ToString(), ttl: 10);

        await _harness.QueryAsync(name);
        uint trigger = (uint)_harness.Server.CachePrefetchTrigger;
        await DnsRequest.WaitUntilAsync(
            () => Cached(name).TTL <= trigger,
            "the cached answer to reach the prefetch trigger"
        );
        Upstream.SetAddress(name, after.ToString(), ttl: 10);

        DnsDatagram fromCache = await _harness.QueryAsync(name);
        Assert.Equal(before, ResolutionTests.AddressOf(Assert.Single(fromCache.Answer)));

        await DnsRequest.WaitUntilAsync(
            () => ResolutionTests.AddressOf(Cached(name)).Equals(after),
            "the prefetch to store the new answer"
        );
        DnsDatagram refreshed = await _harness.QueryAsync(name);

        Assert.Equal(after, ResolutionTests.AddressOf(Assert.Single(refreshed.Answer)));
        Assert.Equal(2, Upstream.QueriesFor(name));
    }

    /// <summary>
    /// Proving that nothing happens needs a wait. The half second is long enough for a prefetch to
    /// reach the upstream on an idle machine, so under load this test can pass when it should fail,
    /// never the other way round.
    /// </summary>
    [Fact]
    public async Task AnswerOutsideTheTriggerWindow_IsNotRefreshed()
    {
        const string name = "fresh.prefetch.example";
        Upstream.SetAddress(name, "198.51.100.22", ttl: 60);

        await _harness.QueryAsync(name);
        await _harness.QueryAsync(name);
        await Task.Delay(TimeSpan.FromMilliseconds(500), TestContext.Current.CancellationToken);

        Assert.Equal(1, Upstream.QueriesFor(name));
    }

    /// <summary>Reads the cached A record without marking it used or triggering a prefetch.</summary>
    private DnsResourceRecord Cached(string name)
    {
        List<DnsResourceRecord> records = [];
        _harness.Server.CacheZoneManager.ListAllRecords(name, records);
        return Assert.Single(records);
    }

    public sealed class Running : IAsyncLifetime
    {
        private LoopbackServer? _harness;

        internal LoopbackServer Harness => _harness ?? throw new InvalidOperationException("Not initialized.");

        public async ValueTask InitializeAsync()
        {
            _harness = await LoopbackServer.StartAsync();
        }

        public async ValueTask DisposeAsync()
        {
            if (_harness is not null)
                await _harness.DisposeAsync();
        }
    }
}
