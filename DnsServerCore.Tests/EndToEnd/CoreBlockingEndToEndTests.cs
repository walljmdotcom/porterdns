using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using DnsServerCore.Blocking;
using DnsServerCore.Data;
using DnsServerCore.Dns;
using DnsServerCore.Tests.Blocking;
using TechnitiumLibrary.Net;
using TechnitiumLibrary.Net.Dns;
using TechnitiumLibrary.Net.Dns.ResourceRecords;
using Xunit;

namespace DnsServerCore.Tests.EndToEnd;

/// <summary>
/// The core blocking seen from a client: a blocked name's answer in each style, an allowed name under a blocked one,
/// a CNAME to a blocked name, and a pause.
/// </summary>
public sealed class CoreBlockingEndToEndTests
{
    private const string Blocked = "ads.example";
    private const string Upstream = "198.51.100.40";

    [Fact]
    public async Task ABlockedName_AnswersNoSuchName_WithoutAskingUpstream()
    {
        await using Rig rig = await Rig.StartAsync();
        rig.Server.BlockingType = DnsServerBlockingType.NxDomain;

        DnsDatagram response = await rig.Harness.QueryAsync("Sub.ADS.example");

        Assert.Equal(DnsResponseCode.NxDomain, response.RCODE);
        Assert.Empty(response.Answer);
        DnsResourceRecord soa = Assert.Single(response.Authority);
        Assert.Equal(DnsResourceRecordType.SOA, soa.Type);
        Assert.Equal("ads.example", soa.Name, ignoreCase: true);
        Assert.True(response.RecursionAvailable);
        Assert.Equal(0, rig.Harness.Upstream.TotalQueries);
        Assert.Equal(1, rig.Blocking.Rules().Single(static r => r.Value == Blocked).HitsToday);
    }

    [Fact]
    public async Task ABlockedName_AnswersTheUnspecifiedOrCustomAddresses_AndNoDataForOtherTypes()
    {
        await using Rig rig = await Rig.StartAsync();

        rig.Server.BlockingType = DnsServerBlockingType.AnyAddress;
        Assert.Equal(["0.0.0.0"], Addresses(await rig.Harness.QueryAsync(Blocked)));
        Assert.Equal(["::"], Addresses(await rig.Harness.QueryAsync(Blocked, DnsResourceRecordType.AAAA)));

        DnsDatagram mx = await rig.Harness.QueryAsync(Blocked, DnsResourceRecordType.MX);
        Assert.Equal(DnsResponseCode.NoError, mx.RCODE);
        Assert.Empty(mx.Answer);
        Assert.Equal(DnsResourceRecordType.SOA, Assert.Single(mx.Authority).Type);

        rig.Server.BlockingType = DnsServerBlockingType.CustomAddress;
        rig.Server.CustomBlockingARecords = [new DnsARecordData(IPAddress.Parse("192.0.2.250"))];
        rig.Server.CustomBlockingAAAARecords = [];
        Assert.Equal(["192.0.2.250"], Addresses(await rig.Harness.QueryAsync(Blocked)));

        DnsDatagram noV6 = await rig.Harness.QueryAsync(Blocked, DnsResourceRecordType.AAAA);
        Assert.Empty(noV6.Answer);
        Assert.Equal(DnsResponseCode.NoError, noV6.RCODE);
        Assert.Equal(0, rig.Harness.Upstream.TotalQueries);
    }

    [Fact]
    public async Task ATxtQueryForABlockedName_SaysWhy_WhenReportsAreOn()
    {
        await using Rig rig = await Rig.StartAsync();
        rig.Server.AllowTxtBlockingReport = true;

        DnsDatagram response = await rig.Harness.QueryAsync("x." + Blocked, DnsResourceRecordType.TXT);

        DnsResourceRecord txt = Assert.Single(response.Answer);
        string text = Assert.IsType<DnsTXTRecordData>(txt.RDATA).GetText();
        Assert.Equal("source=porter; rule=" + Blocked, text);
    }

    [Fact]
    public async Task ATxtQueryForABlockedName_IsBlockedLikeAnyType_WhenReportsAreOff()
    {
        await using Rig rig = await Rig.StartAsync();
        rig.Server.AllowTxtBlockingReport = false;
        rig.Server.BlockingType = DnsServerBlockingType.NxDomain;

        DnsDatagram response = await rig.Harness.QueryAsync(Blocked, DnsResourceRecordType.TXT);

        Assert.Equal(DnsResponseCode.NxDomain, response.RCODE);
        Assert.Empty(response.Answer);
        Assert.Equal(0, rig.Harness.Upstream.TotalQueries);
    }

    /// <summary>An allow rule under a blocked name is answered, and the rest of the blocked name stays blocked.</summary>
    [Fact]
    public async Task AnAllowedName_UnderABlockedOne_IsAnswered()
    {
        await using Rig rig = await Rig.StartAsync();
        rig.Harness.Upstream.SetAddress("ok." + Blocked, Upstream);
        await rig.Blocking.AddRuleAsync(BlockingAction.Allow, BlockingRuleKind.Domain, "ok." + Blocked, null, null, null);

        Assert.Equal([Upstream], Addresses(await rig.Harness.QueryAsync("ok." + Blocked)));

        rig.Server.BlockingType = DnsServerBlockingType.NxDomain;
        Assert.Equal(DnsResponseCode.NxDomain, (await rig.Harness.QueryAsync("other." + Blocked)).RCODE);
    }

    /// <summary>
    /// A name the blocking has nothing on, resolved through a CNAME to a blocked name, gets the blocked answer after
    /// the CNAME. An allow rule on the name asked for lets the whole answer through.
    /// </summary>
    [Fact]
    public async Task ACnameToABlockedName_GetsTheBlockedAnswer_UnlessTheNameAskedForIsAllowed()
    {
        await using Rig rig = await Rig.StartAsync();
        rig.Server.BlockingType = DnsServerBlockingType.NxDomain;
        const string Cloaked = "cdn.example";
        const string Target = "tracker." + Blocked;
        DnsCNAMERecordData cname = new(Target);
        DnsARecordData address = new(IPAddress.Parse(Upstream));
        rig.Harness.Upstream.Set(
            Cloaked,
            DnsResourceRecordType.A,
            new DnsResourceRecord(Cloaked, DnsResourceRecordType.CNAME, DnsClass.IN, 300, cname),
            new DnsResourceRecord(Target, DnsResourceRecordType.A, DnsClass.IN, 300, address)
        );

        // The forwarder resolution asks for the CNAME's target on its own too.
        rig.Harness.Upstream.SetAddress(Target, Upstream);

        DnsDatagram cloaked = await rig.Harness.QueryAsync(Cloaked);

        Assert.Equal(DnsResponseCode.NxDomain, cloaked.RCODE);
        Assert.Equal(DnsResourceRecordType.CNAME, Assert.Single(cloaked.Answer).Type);

        await rig.Blocking.AddRuleAsync(BlockingAction.Allow, BlockingRuleKind.Domain, Cloaked, null, null, null);
        rig.Server.CacheZoneManager.Flush();

        DnsDatagram allowed = await rig.Harness.QueryAsync(Cloaked);

        Assert.Equal(DnsResponseCode.NoError, allowed.RCODE);
        Assert.Equal(["CNAME", Upstream], Addresses(allowed));
    }

    [Fact]
    public async Task APause_OrBlockingTurnedOff_OrABypassNetwork_LetsABlockedNameThrough()
    {
        await using Rig rig = await Rig.StartAsync();
        rig.Harness.Upstream.AnswerEveryName(Upstream, 0);
        rig.Server.BlockingType = DnsServerBlockingType.NxDomain;

        Assert.Equal(DnsResponseCode.NxDomain, (await rig.Harness.QueryAsync("a." + Blocked)).RCODE);

        await rig.Blocking.PauseAsync(5);
        Assert.Equal([Upstream], Addresses(await rig.Harness.QueryAsync("b." + Blocked)));

        await rig.Blocking.ResumeAsync();
        Assert.Equal(DnsResponseCode.NxDomain, (await rig.Harness.QueryAsync("c." + Blocked)).RCODE);

        rig.Server.EnableBlocking = false;
        Assert.Equal([Upstream], Addresses(await rig.Harness.QueryAsync("d." + Blocked)));

        rig.Server.EnableBlocking = true;
        rig.Server.BlockingBypassList = [NetworkAddress.Parse("127.0.0.0/8")];
        Assert.Equal([Upstream], Addresses(await rig.Harness.QueryAsync("e." + Blocked)));
    }

    /// <summary>
    /// Each finished query is reported once, with how it ended and how long it took, and a blocked one with the
    /// rule that blocked it. The query history is built on this.
    /// </summary>
    [Fact]
    public async Task AFinishedQuery_IsReportedWithHowItEnded_AndWhatBlockedIt()
    {
        await using Rig rig = await Rig.StartAsync();
        rig.Harness.Upstream.AnswerEveryName(Upstream, 0);
        ConcurrentQueue<AnsweredQuery> answered = new();
        rig.Server.QueryAnswered = answered.Enqueue;

        await rig.Harness.QueryAsync("X." + Blocked);
        await rig.Harness.QueryAsync("fine.example");
        await DnsRequest.WaitUntilAsync(() => Task.FromResult(answered.Count >= 2), "both queries to be reported");
        rig.Server.QueryAnswered = null;

        Assert.Equal(2, answered.Count);
        AnsweredQuery blocked = answered.Single(static query => query.Blocked.Blocked);
        long ruleId = rig.Blocking.Rules().Single(static rule => rule.Value == Blocked).Id;
        Assert.Equal(new BlockingVerdict(true, BlockingSource.Rule, ruleId, null, Blocked), blocked.Blocked);
        Assert.Equal(DnsServerCore.ApplicationCommon.DnsServerResponseType.Blocked, blocked.ResponseType);
        Assert.Equal("X." + Blocked, blocked.Request?.Question[0].Name);
        Assert.True(blocked.Elapsed > TimeSpan.Zero);

        AnsweredQuery resolved = answered.Single(static query => !query.Blocked.Blocked);
        Assert.Equal(DnsServerCore.ApplicationCommon.DnsServerResponseType.Recursive, resolved.ResponseType);
        Assert.Equal(DnsResponseCode.NoError, resolved.Response?.RCODE);
        Assert.True(resolved.Elapsed > TimeSpan.Zero);
    }

    private static string[] Addresses(DnsDatagram response) =>
    [
        .. response.Answer.Select(
            static record => record.RDATA switch
            {
                DnsARecordData a => a.Address.ToString(),
                DnsAAAARecordData aaaa => aaaa.Address.ToString(),
                _ => record.Type.ToString(),
            }
        ),
    ];

    /// <summary>A loopback server whose core blocking has one rule: block ads.example for everyone.</summary>
    private sealed class Rig : IAsyncDisposable
    {
        private Rig(LoopbackServer harness, BlockingManager blocking)
        {
            Harness = harness;
            Blocking = blocking;
        }

        public LoopbackServer Harness { get; }

        public BlockingManager Blocking { get; }

        public DnsServer Server => Harness.Server;

        public static async Task<Rig> StartAsync()
        {
            LoopbackServer harness = await LoopbackServer.StartAsync();
            DataStore data = await DataStore.OpenAsync(harness.Folder.Path, TestContext.Current.CancellationToken);
            BlockingManager blocking = await BlockingManager.OpenAsync(
                data.Porter,
                harness.Folder.Path,
                [],
                harness.Server.LogManager,
                static () => new FakeWeb(new ConcurrentDictionary<string, string>()),
                static _ => null,
                TimeProvider.System,
                TestContext.Current.CancellationToken
            );
            await blocking.AddRuleAsync(BlockingAction.Block, BlockingRuleKind.Domain, Blocked, null, null, null);

            harness.Server.Blocking = blocking;
            harness.Server.EnableBlocking = true;
            return new Rig(harness, blocking);
        }

        public async ValueTask DisposeAsync()
        {
            Harness.Server.Blocking = null;
            await Harness.DisposeAsync();
            await Blocking.DisposeAsync();
        }
    }
}
