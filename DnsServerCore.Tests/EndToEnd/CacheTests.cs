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
    /// An add that takes the cache past <see cref="CacheZoneManager.MaximumEntries"/> starts a trim back
    /// to 90% of it, without waiting for the maintenance timer, and the count still matches what the
    /// cache holds afterward.
    /// </summary>
    [Fact]
    public async Task EntryLimit_IsAppliedAsEntriesAreAdded()
    {
        const int limit = 100;
        const int names = 400;

        await using LoopbackServer harness = await LoopbackServer.StartAsync();
        CacheZoneManager cache = harness.Server.CacheZoneManager;
        cache.MaximumEntries = limit;
        harness.Upstream.AnswerEveryName("198.51.100.14", 300);
        string[] all = [.. Enumerable.Range(1, names).Select(static i => $"burst-{i}.limit.example")];

        await Task.WhenAll(all.Select(name => harness.QueryAsync(name)));
        await DnsRequest.WaitUntilAsync(() => cache.TotalEntries <= limit, "the cache to trim back to its limit");

        // Entries last used in the same clock tick share a key, so a trim can remove a few past 90%.
        Assert.InRange(cache.TotalEntries, limit - (limit / 10) - 10, limit);
        Assert.Equal(cache.TotalEntries, all.Count(name => CachedRecords(harness, name).Count > 0));
    }

    /// <summary>
    /// Once the count is more than a tenth over the limit, the change that put it there trims before it
    /// returns rather than leaving the trim to the thread pool.
    /// </summary>
    [Fact]
    public async Task EntryLimit_IsAppliedAtOnceWhenTheCountIsATenthOverIt()
    {
        const int names = 30;
        const int limit = 20;

        await using LoopbackServer harness = await LoopbackServer.StartAsync();
        CacheZoneManager cache = harness.Server.CacheZoneManager;
        cache.MaximumEntries = 0;
        harness.Upstream.AnswerEveryName("198.51.100.29", 300);
        string[] all = [.. Enumerable.Range(1, names).Select(static i => $"over-{i}.limit.example")];
        foreach (string name in all)
            await harness.QueryAsync(name);

        Assert.Equal(names, cache.TotalEntries);
        cache.MaximumEntries = limit;

        // A trim leaves 90% of the limit, keeping the most recently added.
        const int kept = limit - (limit / 10);
        Assert.Equal(kept, cache.TotalEntries);
        Assert.All(all[..^kept], name => Assert.Empty(CachedRecords(harness, name)));
        Assert.All(all[^kept..], name => Assert.Single(CachedRecords(harness, name)));
    }

    /// <summary>
    /// A trim removes an expired or stale entry before any live one, then live entries least recently
    /// used first, where a read counts as a use.
    /// </summary>
    [Fact]
    public async Task EntryLimit_RemovesStaleEntriesThenTheLeastRecentlyUsed()
    {
        const int limit = 10;
        const string stale = "stale.order.example";
        const string added = "added.order.example";
        string[] live = [.. Enumerable.Range(1, limit - 1).Select(static i => $"live-{i}.order.example")];

        await using LoopbackServer harness = await StartWithOneSecondMinimumTtlAsync();
        CacheZoneManager cache = harness.Server.CacheZoneManager;
        cache.MaximumEntries = limit;
        harness.Upstream.AnswerEveryName("198.51.100.18", 300);
        harness.Upstream.SetAddress(stale, "198.51.100.19", ttl: 1);

        await harness.QueryAsync(stale);
        DnsResourceRecord staleRecord = Assert.Single(CachedRecords(harness, stale));
        await DnsRequest.WaitUntilAsync(() => staleRecord.IsStale, "the short-lived answer to go stale");

        foreach (string name in live)
            await harness.QueryAsync(name);

        // Read every live entry but the last added, so it becomes the least recently used.
        foreach (string name in live[..^1])
            Assert.NotNull(await cache.QueryAsync(DnsRequest.For(name)));

        Assert.Equal(limit, cache.TotalEntries);
        await harness.QueryAsync(added);
        await DnsRequest.WaitUntilAsync(() => cache.TotalEntries < limit, "the add past the limit to trim");

        Assert.Equal(limit - 1, cache.TotalEntries);
        Assert.Empty(CachedRecords(harness, stale));
        Assert.Empty(CachedRecords(harness, live[^1]));
        Assert.All(live[..^1], name => Assert.Single(CachedRecords(harness, name)));
        Assert.Single(CachedRecords(harness, added));
    }

    /// <summary>
    /// Reading an A answer with more than one address marks it used, as reading any other answer does,
    /// so a trim keeps it over an entry read before it.
    /// </summary>
    [Fact]
    public async Task MultiAddressAnswer_IsKeptByARecentRead()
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

        await harness.QueryAsync(multi);
        await harness.QueryAsync(single);
        Assert.Equal(2, cache.TotalEntries);

        DnsDatagram multiFromCache = await harness.QueryAsync(multi);
        Assert.Equal(2, multiFromCache.Answer.Count);
        Assert.Equal(1, harness.Upstream.QueriesFor(multi));

        cache.MaximumEntries = 1;
        await DnsRequest.WaitUntilAsync(() => cache.TotalEntries == 1, "lowering the limit to trim");

        Assert.Empty(CachedRecords(harness, single));
        Assert.Equal(2, CachedRecords(harness, multi).Count);
    }

    public static TheoryData<string> ReadPaths() =>
        new(
            "A, one address",
            "A, two addresses",
            "AAAA, two addresses",
            "CNAME to two addresses",
            "MX exchange with two addresses",
            "ANY over two addresses and a NODATA"
        );

    /// <summary>
    /// Every cache read marks each entry it answers from as used, including the CNAME target, the
    /// additional addresses of an MX answer, and each set an ANY answer collects. An entry the read
    /// passes over, such as a NODATA entry under ANY, stays unmarked.
    /// </summary>
    [Theory]
    [MemberData(nameof(ReadPaths))]
    public async Task CacheRead_MarksEachEntryItAnswersFrom(string path)
    {
        ReadPath read = ReadPathFor(path);
        read.Configure(Upstream);
        foreach (CacheEntry prime in read.Primes)
            await _harness.QueryAsync(prime.Name, prime.Type);

        DateTime beforeRead = DateTime.UtcNow;
        await Task.Delay(20, TestContext.Current.CancellationToken);
        DnsDatagram? response = await Cache.QueryAsync(DnsRequest.For(read.Query.Name, read.Query.Type));

        Assert.NotNull(response);
        Assert.NotEmpty(response.Answer);
        foreach (CacheEntry entry in read.Marked)
            Assert.All(CachedSet(entry), record => Assert.True(LastUsedOn(record) > beforeRead, entry.ToString()));

        foreach (CacheEntry entry in read.Unmarked)
            Assert.All(CachedSet(entry), record => Assert.True(LastUsedOn(record) <= beforeRead, entry.ToString()));
    }

    private static ReadPath ReadPathFor(string path)
    {
        const string one = "one.read.example";
        const string two = "two.read.example";
        const string six = "six.read.example";
        const string alias = "alias.read.example";
        const string target = "target.read.example";
        const string mail = "mail.read.example";
        const string exchange = "mx.mail.read.example";
        const string any = "any.read.example";

        return path switch
        {
            "A, one address" => new(
                upstream => upstream.SetAddress(one, "198.51.100.20"),
                [new(one, DnsResourceRecordType.A)],
                new(one, DnsResourceRecordType.A),
                [new(one, DnsResourceRecordType.A)],
                []
            ),
            "A, two addresses" => new(
                upstream => upstream.Set(
                    two,
                    DnsResourceRecordType.A,
                    AddressRecord(two, "198.51.100.21"),
                    AddressRecord(two, "198.51.100.22")
                ),
                [new(two, DnsResourceRecordType.A)],
                new(two, DnsResourceRecordType.A),
                [new(two, DnsResourceRecordType.A)],
                []
            ),
            "AAAA, two addresses" => new(
                upstream => upstream.Set(
                    six,
                    DnsResourceRecordType.AAAA,
                    Ipv6Record(six, "2001:db8::1"),
                    Ipv6Record(six, "2001:db8::2")
                ),
                [new(six, DnsResourceRecordType.AAAA)],
                new(six, DnsResourceRecordType.AAAA),
                [new(six, DnsResourceRecordType.AAAA)],
                []
            ),
            // The server asks for the target on its own, so the upstream answers that too.
            "CNAME to two addresses" => new(
                upstream =>
                {
                    DnsResourceRecord[] addresses =
                    [
                        AddressRecord(target, "198.51.100.23"),
                        AddressRecord(target, "198.51.100.24"),
                    ];
                    upstream.Set(
                        alias,
                        DnsResourceRecordType.A,
                        [Record(alias, DnsResourceRecordType.CNAME, new DnsCNAMERecordData(target)), .. addresses]
                    );
                    upstream.Set(target, DnsResourceRecordType.A, addresses);
                },
                [new(alias, DnsResourceRecordType.A)],
                new(alias, DnsResourceRecordType.A),
                [new(alias, DnsResourceRecordType.CNAME), new(target, DnsResourceRecordType.A)],
                []
            ),
            "MX exchange with two addresses" => new(
                upstream =>
                {
                    upstream.Set(
                        mail,
                        DnsResourceRecordType.MX,
                        Record(mail, DnsResourceRecordType.MX, new DnsMXRecordData(10, exchange))
                    );
                    upstream.Set(
                        exchange,
                        DnsResourceRecordType.A,
                        AddressRecord(exchange, "198.51.100.25"),
                        AddressRecord(exchange, "198.51.100.26")
                    );
                },
                [new(exchange, DnsResourceRecordType.A), new(mail, DnsResourceRecordType.MX)],
                new(mail, DnsResourceRecordType.MX),
                [new(mail, DnsResourceRecordType.MX), new(exchange, DnsResourceRecordType.A)],
                []
            ),
            "ANY over two addresses and a NODATA" => new(
                upstream => upstream.Set(
                    any,
                    DnsResourceRecordType.A,
                    AddressRecord(any, "198.51.100.27"),
                    AddressRecord(any, "198.51.100.28")
                ),
                [new(any, DnsResourceRecordType.A), new(any, DnsResourceRecordType.AAAA)],
                new(any, DnsResourceRecordType.ANY),
                [new(any, DnsResourceRecordType.A)],
                [new(any, DnsResourceRecordType.AAAA)]
            ),
            _ => throw new ArgumentOutOfRangeException(nameof(path), path, "No such read path."),
        };
    }

    /// <summary>The cached set for one name and type, which must hold at least one record.</summary>
    private List<DnsResourceRecord> CachedSet(CacheEntry entry)
    {
        List<DnsResourceRecord> set = CachedRecords(_harness, entry.Name).FindAll(record => record.Type == entry.Type);
        Assert.NotEmpty(set);
        return set;
    }

    private static DateTime LastUsedOn(DnsResourceRecord record) => record.GetCacheRecordInfo().LastUsedOn;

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
        Record(name, DnsResourceRecordType.A, new DnsARecordData(IPAddress.Parse(address)));

    private static DnsResourceRecord Ipv6Record(string name, string address) =>
        Record(name, DnsResourceRecordType.AAAA, new DnsAAAARecordData(IPAddress.Parse(address)));

    private static DnsResourceRecord Record(string name, DnsResourceRecordType type, DnsResourceRecordData data) =>
        new(name, type, DnsClass.IN, 300, data);

    private readonly record struct CacheEntry(string Name, DnsResourceRecordType Type);

    /// <summary>
    /// One way of reading the cache: the upstream answers to set, the queries that fill the cache, the
    /// cache read itself, and the entries that read must and must not mark as used.
    /// </summary>
    private sealed record ReadPath(
        Action<FakeUpstream> Configure,
        CacheEntry[] Primes,
        CacheEntry Query,
        CacheEntry[] Marked,
        CacheEntry[] Unmarked
    );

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
