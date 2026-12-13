using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading.Tasks;
using DnsServerCore.Data;
using DnsServerCore.Dns;
using DnsServerCore.Dns.ResourceRecords;
using DnsServerCore.Dns.ZoneManagers;
using DnsServerCore.Forwarding;
using DnsServerCore.History;
using DnsServerCore.Tests.Blocking;
using DnsServerCore.Tests.Forwarding;
using TechnitiumLibrary.Net.Dns;
using TechnitiumLibrary.Net.Dns.ResourceRecords;
using Xunit;

namespace DnsServerCore.Tests.EndToEnd;

/// <summary>
/// The query log's <c>via</c> through a running server: which forwarder gave a resolved answer, the same source for
/// a cache hit, and none for a local answer. Resolution from the root servers can't run here, since the root hints
/// are fixed to port 53, so its source is checked through the cache it fills instead.
/// </summary>
public sealed class QueryViaTests
{
    [Fact]
    public async Task AForwardedAnswer_NamesItsForwarder_AndACacheHitNamesItToo()
    {
        const string name = "www.via.example";
        await using LoopbackServer harness = await LoopbackServer.StartAsync();
        await using Recorder history = await Recorder.AttachAsync(harness);
        harness.Upstream.SetAddress(name, "198.51.100.40");

        await history.AskAsync(name);
        await history.AskAsync(name);

        QueryRow[] rows = await history.RowsAsync(2);
        string forwarder = harness.Upstream.EndPoint.ToString();
        Assert.Equal([QueryResult.Resolved, QueryResult.Cached], rows.Select(static row => (QueryResult)row.Result));
        Assert.All(rows, row => Assert.Equal(forwarder, row.Via));
        Assert.Equal(1, harness.Upstream.QueriesFor(name));
    }

    [Fact]
    public async Task EachOfTwoForwarders_IsNamedForTheAnswersItGave()
    {
        await using LoopbackServer harness = await LoopbackServer.StartAsync();
        await using FakeUpstream second = new();
        await using Recorder history = await Recorder.AttachAsync(harness);
        FakeUpstream first = harness.Upstream;
        harness.Server.Forwarders =
        [
            new NameServerAddress(first.EndPoint, DnsTransportProtocol.Udp),
            new NameServerAddress(second.EndPoint, DnsTransportProtocol.Udp),
        ];
        first.AnswerEveryName("198.51.100.41", 300);
        second.AnswerEveryName("198.51.100.42", 300);

        first.Silent = true;
        await history.AskAsync("one.two.example");
        first.Silent = false;
        second.Silent = true;
        await history.AskAsync("two.two.example");

        QueryRow[] rows = await history.RowsAsync(2);
        Assert.Equal(["one.two.example", "two.two.example"], rows.Select(static row => row.Name));
        Assert.Equal(second.EndPoint.ToString(), rows[0].Via);
        Assert.Equal(first.EndPoint.ToString(), rows[1].Via);
    }

    [Fact]
    public async Task ARulesAnswer_NamesTheRulesForwarder()
    {
        await using LoopbackServer harness = await LoopbackServer.StartAsync();
        await using FakeUpstream ruled = new();
        await using Recorder history = await Recorder.AttachAsync(harness);
        ruled.AnswerEveryName("198.51.100.43", 300);
        harness.Upstream.AnswerEveryName("198.51.100.44", 300);

        using ConfigFolder folder = new();
        ForwardingRules rules = await ForwardingRulesTests.OpenAsync(folder);
        await rules.SetAsync(
            [ForwardingRulesTests.Rule(["corp.example"], ruled.EndPoint.ToString())],
            TestContext.Current.CancellationToken
        );
        harness.Server.ForwardingRules = rules;

        await history.AskAsync("app.corp.example");
        await history.AskAsync("www.other.example");
        await history.AskAsync("app.corp.example");

        QueryRow[] rows = await history.RowsAsync(3);
        Assert.Equal(
            [
                ("app.corp.example", QueryResult.Resolved, ruled.EndPoint.ToString()),
                ("www.other.example", QueryResult.Resolved, harness.Upstream.EndPoint.ToString()),
                ("app.corp.example", QueryResult.Cached, ruled.EndPoint.ToString()),
            ],
            rows.Select(static row => (row.Name, (QueryResult)row.Result, row.Via))
        );
    }

    /// <summary>
    /// Clients asking for a name the server is already resolving wait on that one resolution, and each of their
    /// answers names the forwarder it came from.
    /// </summary>
    [Fact]
    public async Task EveryClientWaitingOnOneResolution_GetsItsSource()
    {
        const string name = "shared.via.example";
        const int clients = 5;
        await using LoopbackServer harness = await LoopbackServer.StartAsync();
        await using Recorder history = await Recorder.AttachAsync(harness);
        harness.Upstream.SetAddress(name, "198.51.100.45");
        harness.Upstream.ResponseDelay = TimeSpan.FromSeconds(1);

        await Task.WhenAll(Enumerable.Range(0, clients).Select(_ => harness.QueryAsync(name)));

        QueryRow[] rows = await history.RowsAsync(clients);
        Assert.Equal(1, harness.Upstream.QueriesFor(name));
        Assert.All(rows, row => Assert.Equal(harness.Upstream.EndPoint.ToString(), row.Via));
        Assert.True(
            rows.Count(static row => (QueryResult)row.Result == QueryResult.Resolved) > 1,
            "More than one client should have waited on the shared resolution."
        );
    }

    /// <summary>
    /// A forwarder that answers a name with only its CNAME leaves the server to resolve the target on its own, and
    /// the answer still names the forwarder that answered the name asked.
    /// </summary>
    [Fact]
    public async Task ACnameAnswer_NamesTheForwarderOfTheNameAsked()
    {
        const string alias = "alias.via.example";
        const string target = "target.elsewhere.example";
        await using LoopbackServer harness = await LoopbackServer.StartAsync();
        await using Recorder history = await Recorder.AttachAsync(harness);
        harness.Upstream.Set(
            alias,
            DnsResourceRecordType.A,
            new DnsResourceRecord(alias, DnsResourceRecordType.CNAME, DnsClass.IN, 300, new DnsCNAMERecordData(target))
        );
        harness.Upstream.SetAddress(target, "198.51.100.46");

        DnsDatagram response = await harness.QueryAsync(alias);

        Assert.Equal(2, response.Answer.Count);
        QueryRow row = Assert.Single(await history.RowsAsync(1));
        Assert.Equal(QueryResult.Resolved, (QueryResult)row.Result);
        Assert.Equal(harness.Upstream.EndPoint.ToString(), row.Via);
    }

    [Fact]
    public async Task ALocalAnswer_NamesNoSource()
    {
        await using LoopbackServer harness = await LoopbackServer.StartAsync();
        await using Recorder history = await Recorder.AttachAsync(harness);
        harness.AddZone("local.example", "www.local.example", "192.0.2.47");

        await harness.QueryAsync("www.local.example");

        QueryRow row = Assert.Single(await history.RowsAsync(1));
        Assert.Equal(QueryResult.Local, (QueryResult)row.Result);
        Assert.Null(row.Via);
    }

    /// <summary>
    /// What a resolution from the root servers caches is kept as the root servers' answer, whichever name server sent
    /// it, while the same response cached any other way keeps its name server.
    /// </summary>
    [Theory]
    [InlineData(true, AnswerSource.RootServersVia)]
    [InlineData(false, "192.0.2.53")]
    public async Task ACachedAnswer_KeepsTheSourceOfTheResolutionThatCachedIt(bool fromRoot, string via)
    {
        const string name = "cached.root.example";
        await using LoopbackServer harness = await LoopbackServer.StartAsync();
        ResolverDnsCache resolverCache = new(harness.Server);
        IDnsCache cache = fromRoot ? new RootServersDnsCache(resolverCache) : resolverCache;

        cache.CacheResponse(AuthoritativeAnswer(name, "192.0.2.53"));
        DnsDatagram? hit = await harness.Server.CacheZoneManager.QueryAsync(DnsRequest.For(name));

        Assert.NotNull(hit);
        Assert.Equal(via, AnswerSource.ViaOf(hit.Metadata));
        Assert.False(CacheZoneManager.CachingRootServersAnswer);
    }

    /// <summary>
    /// The cache file keeps a record's source, the root servers included, so a cache hit after a restart still names
    /// it.
    /// </summary>
    [Theory]
    [InlineData(true, AnswerSource.RootServersVia)]
    [InlineData(false, "127.0.0.1:5353")]
    public void ARecordsSource_SurvivesTheCacheFile(bool fromRoot, string via)
    {
        CacheRecordInfo info = new()
        {
            ResponseMetadata = fromRoot
                ? AnswerSource.RootServersMetadata
                : new DnsDatagramMetadata(NameServerAddress.Parse("127.0.0.1:5353", DnsTransportProtocol.Udp), 0, 1),
        };

        using MemoryStream stream = new();
        using (BinaryWriter writer = new(stream, Encoding.UTF8, leaveOpen: true))
            info.WriteTo(writer);

        stream.Position = 0;
        using BinaryReader reader = new(stream);
        CacheRecordInfo read = new(reader);

        Assert.Equal(via, AnswerSource.ViaOf(read.ResponseMetadata));
    }

    /// <summary>A response with one A record, as the name server at <paramref name="server"/> would send it.</summary>
    private static DnsDatagram AuthoritativeAnswer(string name, string server)
    {
        DnsARecordData address = new(IPAddress.Parse("198.51.100.48"));
        DnsDatagram response = new(
            1,
            true,
            DnsOpcode.StandardQuery,
            true,
            false,
            false,
            false,
            false,
            false,
            DnsResponseCode.NoError,
            [new DnsQuestionRecord(name, DnsResourceRecordType.A, DnsClass.IN)],
            [new DnsResourceRecord(name, DnsResourceRecordType.A, DnsClass.IN, 300, address)]
        );
        response.SetMetadata(NameServerAddress.Parse(server, DnsTransportProtocol.Udp));
        return response;
    }

    /// <summary>A query history on a folder of its own, told of every query a running server finishes.</summary>
    private sealed class Recorder : IAsyncDisposable
    {
        private static readonly QueryFilter Everything = new(null, null, null, null, null, null, null, null);

        private readonly ConfigFolder _folder;
        private readonly LogManager _log;
        private readonly LoopbackServer _harness;

        private int _asked;

        private Recorder(ConfigFolder folder, LogManager log, QueryHistory history, LoopbackServer harness)
        {
            _folder = folder;
            _log = log;
            History = history;
            _harness = harness;
        }

        public QueryHistory History { get; }

        /// <summary>
        /// Asks for a name and waits until the query is logged. The server logs a query after sending its answer, so
        /// a query asked without this wait can be logged ahead of the one before it.
        /// </summary>
        public async Task AskAsync(string name)
        {
            await _harness.QueryAsync(name);
            await RowsAsync(++_asked);
        }

        public static async Task<Recorder> AttachAsync(LoopbackServer harness)
        {
            ConfigFolder folder = new();
            DataStore data = await DataStore.OpenAsync(folder.Path, TestContext.Current.CancellationToken);
            LogManager log = new(false, folder.Path);
            QueryHistory history = await QueryHistory.OpenAsync(
                data.History,
                data.Porter,
                await QueryHistory.ReadOptionsAsync(data.Porter, TestContext.Current.CancellationToken),
                log,
                static _ => null,
                TimeProvider.System,
                TestContext.Current.CancellationToken
            );

            harness.Server.QueryAnswered = history.Record;
            return new Recorder(folder, log, history, harness);
        }

        /// <summary>Waits for <paramref name="count"/> rows, and returns them oldest first.</summary>
        public async Task<QueryRow[]> RowsAsync(int count)
        {
            QueryRow[] rows = [];
            await DnsRequest.WaitUntilAsync(
                async () =>
                {
                    QueryPage page = await History.PageAsync(
                        Everything,
                        null,
                        100,
                        TestContext.Current.CancellationToken
                    );
                    rows = [.. page.Items.Reverse()];
                    return rows.Length >= count;
                },
                count + " queries to be logged"
            );

            Assert.Equal(count, rows.Length);
            return rows;
        }

        public async ValueTask DisposeAsync()
        {
            _harness.Server.QueryAnswered = null;
            await History.DisposeAsync();
            await _log.DisposeAsync();
            _folder.Dispose();
        }
    }
}
