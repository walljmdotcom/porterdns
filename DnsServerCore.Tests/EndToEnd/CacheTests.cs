using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using DnsServerCore.Dns.ResourceRecords;
using DnsServerCore.Dns.ZoneManagers;
using DnsServerCore.Tests.Blocking;
using TechnitiumLibrary.Net.Dns;
using TechnitiumLibrary.Net.Dns.ResourceRecords;
using Xunit;

namespace DnsServerCore.Tests.EndToEnd;

/// <summary>
/// What the cache stores from upstream answers, for how long, and how its entry limit is applied.
/// </summary>
public sealed class CacheTests : IClassFixture<CacheTests.Running>
{
    private readonly LoopbackServer _harness;

    public CacheTests(Running running)
    {
        _harness = running.Harness;
    }

    private FakeUpstream Upstream => _harness.Upstream;

    private CacheZoneManager Cache => _harness.Server.CacheZoneManager;

    [Fact]
    public async Task PositiveAnswer_IsStoredAsOneEntryWithTheUpstreamTtl()
    {
        const string name = "stored.cache.example";
        Upstream.SetAddress(name, "198.51.100.10", ttl: 300);
        long before = Cache.TotalEntries;

        await _harness.QueryAsync(name);

        DnsResourceRecord cached = Assert.Single(CachedRecords(_harness, name));
        Assert.Equal(DnsResourceRecordType.A, cached.Type);
        Assert.Equal(300u, cached.OriginalTtlValue);
        Assert.InRange(cached.TTL, 295u, 300u);
        Assert.Equal(before + 1, Cache.TotalEntries);
    }

    [Theory]
    [InlineData("short.cache.example", 5u, CacheZoneManager.MINIMUM_RECORD_TTL)]
    [InlineData("long.cache.example", 30u * 24 * 60 * 60, CacheZoneManager.MAXIMUM_RECORD_TTL)]
    public async Task UpstreamTtl_IsClampedToTheCacheTtlLimits(string name, uint upstreamTtl, uint cachedTtl)
    {
        Upstream.SetAddress(name, "198.51.100.11", ttl: upstreamTtl);

        DnsDatagram first = await _harness.QueryAsync(name);
        DnsDatagram second = await _harness.QueryAsync(name);

        Assert.Equal(cachedTtl, Assert.Single(CachedRecords(_harness, name)).OriginalTtlValue);
        Assert.InRange(first.Answer[0].TTL, cachedTtl - 5, cachedTtl);
        Assert.InRange(second.Answer[0].TTL, cachedTtl - 5, cachedTtl);
        Assert.Equal(1, Upstream.QueriesFor(name));
    }

    [Fact]
    public async Task NxDomain_IsStoredForTheSoaNegativeTtl()
    {
        const string name = "absent.cache.example";

        DnsDatagram first = await _harness.QueryAsync(name);
        DnsDatagram second = await _harness.QueryAsync(name);

        Assert.Equal(DnsResponseCode.NxDomain, first.RCODE);
        Assert.Equal(DnsResponseCode.NxDomain, second.RCODE);
        Assert.Equal(DnsResourceRecordType.SOA, Assert.Single(second.Authority).Type);
        DnsResourceRecord cached = Assert.Single(CachedRecords(_harness, name));
        Assert.IsType<DnsCache.DnsSpecialCacheRecordData>(cached.RDATA);
        Assert.Equal(Upstream.NegativeTtl, cached.OriginalTtlValue);
        Assert.Equal(1, Upstream.QueriesFor(name));
    }

    [Fact]
    public async Task NoData_IsStoredSoTheSecondQueryStaysLocal()
    {
        const string name = "v4.cache.example";
        Upstream.SetAddress(name, "198.51.100.12");

        DnsDatagram first = await _harness.QueryAsync(name, DnsResourceRecordType.AAAA);
        DnsDatagram second = await _harness.QueryAsync(name, DnsResourceRecordType.AAAA);

        Assert.Equal(DnsResponseCode.NoError, first.RCODE);
        Assert.Equal(DnsResponseCode.NoError, second.RCODE);
        Assert.Empty(second.Answer);
        Assert.Equal(1, Upstream.QueriesFor(name, DnsResourceRecordType.AAAA));
    }

    [Fact]
    public async Task PositiveAnswer_IsAskedForAgainOnceItsTtlRunsOut()
    {
        const string name = "expiring.example";

        await using LoopbackServer harness = await StartWithOneSecondMinimumTtlAsync();
        harness.Upstream.SetAddress(name, "198.51.100.13", ttl: 1);

        await harness.QueryAsync(name);
        DnsResourceRecord cached = Assert.Single(CachedRecords(harness, name));
        Assert.Equal(1u, cached.OriginalTtlValue);

        await DnsRequest.WaitUntilAsync(() => cached.IsStale, "the cached answer to expire");
        DnsDatagram afterExpiry = await harness.QueryAsync(name);

        Assert.Equal(DnsResponseCode.NoError, afterExpiry.RCODE);
        Assert.Equal(2, harness.Upstream.QueriesFor(name));
    }

    [Fact]
    public async Task NxDomain_IsAskedForAgainOnceTheSoaNegativeTtlRunsOut()
    {
        const string name = "absent.expiring.example";

        await using LoopbackServer harness = await StartWithOneSecondMinimumTtlAsync();
        harness.Upstream.NegativeTtl = 1;

        await harness.QueryAsync(name);
        DnsResourceRecord cached = Assert.Single(CachedRecords(harness, name));
        Assert.IsType<DnsCache.DnsSpecialCacheRecordData>(cached.RDATA);
        Assert.Equal(1u, cached.OriginalTtlValue);

        await DnsRequest.WaitUntilAsync(() => cached.IsStale, "the cached NXDOMAIN to expire");
        DnsDatagram afterExpiry = await harness.QueryAsync(name);

        Assert.Equal(DnsResponseCode.NxDomain, afterExpiry.RCODE);
        Assert.Equal(2, harness.Upstream.QueriesFor(name));
    }

    /// <summary>
    /// Adding entries never checks <see cref="CacheZoneManager.MaximumEntries"/>. The cache's
    /// maintenance timer, once a minute, calls <see cref="CacheZoneManager.RemoveExpiredRecords"/>,
    /// which trims back to the limit by dropping entries unused for a day, then half a day, and so on
    /// down to one second. An entry used within the last second is never dropped.
    /// </summary>
    /// <remarks>
    /// The limit is set only around each explicit trim, so the maintenance timer finds no limit to
    /// apply if it fires while the test runs.
    /// </remarks>
    [Fact]
    public async Task EntryLimit_IsOnlyAppliedWhenMaintenanceRuns_RecordsCurrentBehavior()
    {
        const int limit = 5;
        const int names = 20;

        await using LoopbackServer harness = await LoopbackServer.StartAsync();
        CacheZoneManager cache = harness.Server.CacheZoneManager;
        string[] all = [.. Enumerable.Range(1, names).Select(static i => $"burst-{i}.limit.example")];
        foreach (string name in all)
            harness.Upstream.SetAddress(name, "198.51.100.14");

        await Task.WhenAll(all.Select(name => harness.QueryAsync(name)));
        Assert.Equal(names, cache.TotalEntries);

        foreach (string name in all)
            Assert.NotNull(cache.Query(DnsRequest.For(name)));

        Assert.Equal(0, TrimTo(cache, limit));
        Assert.Equal(names, cache.TotalEntries);

        await DnsRequest.WaitUntilAsync(
            () => all.All(name => UnusedForOverASecond(Assert.Single(CachedRecords(harness, name)))),
            "every entry to go unused for over a second"
        );

        Assert.Equal(names - limit, TrimTo(cache, limit));
        Assert.Equal(limit, cache.TotalEntries);
    }

    /// <summary>
    /// Reading an answer from the cache marks it used, except an A or AAAA answer with more than one
    /// address: that path shuffles the addresses and returns before marking. Trimming to the entry
    /// limit then drops the multi-address answer as unused even though it was just read.
    /// </summary>
    [Fact]
    public async Task MultiAddressAnswer_IsTrimmedAsUnusedDespiteARecentRead_RecordsCurrentBehavior()
    {
        const string single = "one.lru.example";
        const string multi = "two.lru.example";

        await using LoopbackServer harness = await LoopbackServer.StartAsync();
        CacheZoneManager cache = harness.Server.CacheZoneManager;
        harness.Upstream.SetAddress(single, "198.51.100.15");
        harness.Upstream.Set(
            multi,
            DnsResourceRecordType.A,
            AddressRecord(multi, "198.51.100.16"),
            AddressRecord(multi, "198.51.100.17")
        );

        await harness.QueryAsync(single);
        await harness.QueryAsync(multi);
        Assert.Equal(2, cache.TotalEntries);
        DnsResourceRecord multiRecord = CachedRecords(harness, multi)[0];

        await DnsRequest.WaitUntilAsync(
            () => UnusedForOverASecond(multiRecord),
            "the multi-address answer to go unused for over a second"
        );
        DnsDatagram multiFromCache = await harness.QueryAsync(multi);
        Assert.Equal(2, multiFromCache.Answer.Count);
        Assert.Equal(1, harness.Upstream.QueriesFor(multi));

        // Read the single-address answer straight from the cache, so the trim follows within the second.
        Assert.NotNull(cache.Query(DnsRequest.For(single)));
        Assert.Equal(1, TrimTo(cache, 1));

        Assert.Single(CachedRecords(harness, single));
        Assert.Empty(CachedRecords(harness, multi));
    }

    /// <summary>Runs the cache maintenance trim with the limit set, then turns the limit off again.</summary>
    private static int TrimTo(CacheZoneManager cache, long limit)
    {
        cache.MaximumEntries = limit;
        try
        {
            return cache.RemoveExpiredRecords();
        }
        finally
        {
            cache.MaximumEntries = 0;
        }
    }

    private static bool UnusedForOverASecond(DnsResourceRecord record) =>
        record.GetCacheRecordInfo().LastUsedOn < DateTime.UtcNow.AddSeconds(-1.1);

    private static async Task<LoopbackServer> StartWithOneSecondMinimumTtlAsync()
    {
        LoopbackServer harness = await LoopbackServer.StartAsync();
        harness.Server.CacheZoneManager.MinimumRecordTtl = 1;
        return harness;
    }

    private static List<DnsResourceRecord> CachedRecords(LoopbackServer harness, string name)
    {
        List<DnsResourceRecord> records = [];
        harness.Server.CacheZoneManager.ListAllRecords(name, records);
        return records;
    }

    private static DnsResourceRecord AddressRecord(string name, string address) =>
        new(name, DnsResourceRecordType.A, DnsClass.IN, 300, new DnsARecordData(IPAddress.Parse(address)));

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
