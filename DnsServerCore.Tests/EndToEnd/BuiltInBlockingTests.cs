using System;
using System.IO;
using System.Net;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using DnsServerCore.Dns;
using DnsServerCore.Dns.ZoneManagers;
using DnsServerCore.Tests.Blocking;
using TechnitiumLibrary.Net.Dns;
using TechnitiumLibrary.Net.Dns.ResourceRecords;
using Xunit;

namespace DnsServerCore.Tests.EndToEnd;

/// <summary>
/// The server's built-in blocking seen from a client: the blocked zone, a block list and an allow
/// list loaded from local files, the allowed zone, each blocked-answer style, and the pause.
/// </summary>
public sealed class BuiltInBlockingTests : IClassFixture<BuiltInBlockingTests.Running>
{
    private const string BlockedZone = "blocked.example";
    private const string AllowedUnderBlockedZone = "allowed.blocked.example";
    private const string Listed = "listed.example";
    private const string AllowedUnderListed = "ok.listed.example";

    private readonly Running _running;

    public BuiltInBlockingTests(Running running)
    {
        _running = running;
        Server.BlockingType = DnsServerBlockingType.NxDomain;
        Server.AllowTxtBlockingReport = true;
        Server.EnableBlocking = true;
    }

    private LoopbackServer Harness => _running.Harness;

    private DnsServer Server => Harness.Server;

    public static TheoryData<string, string> BlockedNames() => new()
    {
        { BlockedZone, BlockedZone },
        { "deep.sub." + BlockedZone, BlockedZone },
        { Listed, Listed },
        { "sub." + Listed, Listed },
    };

    private static readonly string[] BlockedNameList =
        [BlockedZone, "deep.sub." + BlockedZone, Listed, "sub." + Listed];

    public static TheoryData<string> Names() => new(BlockedNameList);

    [Theory]
    [MemberData(nameof(BlockedNames))]
    public async Task NxDomainStyle_AnswersNxDomainWithTheParentSoa(string name, string blockedDomain)
    {
        DnsDatagram response = await Harness.QueryAsync(name);

        Assert.Equal(DnsResponseCode.NxDomain, response.RCODE);
        Assert.Empty(response.Answer);
        DnsResourceRecord soa = Assert.Single(response.Authority);
        Assert.Equal(DnsResourceRecordType.SOA, soa.Type);
        Assert.Equal(AuthZoneManager.GetParentZone(blockedDomain), soa.Name);
        Assert.Equal(0, Harness.Upstream.QueriesFor(name));
    }

    [Theory]
    [MemberData(nameof(Names))]
    public async Task AnyAddressStyle_AnswersTheUnspecifiedAddresses(string name)
    {
        Server.BlockingType = DnsServerBlockingType.AnyAddress;

        DnsDatagram a = await Harness.QueryAsync(name);
        DnsDatagram aaaa = await Harness.QueryAsync(name, DnsResourceRecordType.AAAA);

        Assert.Equal(DnsResponseCode.NoError, a.RCODE);
        Assert.Equal(IPAddress.Any, ResolutionTests.AddressOf(Assert.Single(a.Answer)));
        Assert.Equal(IPAddress.IPv6Any, ResolutionTests.AddressOf(Assert.Single(aaaa.Answer)));
        Assert.Equal(name, a.Answer[0].Name, ignoreCase: true);
        Assert.Equal(Server.BlockingAnswerTtl, a.Answer[0].TTL);
        Assert.Equal(0, Harness.Upstream.QueriesFor(name));
    }

    [Theory]
    [MemberData(nameof(Names))]
    public async Task CustomAddressStyle_AnswersTheConfiguredAddresses(string name)
    {
        Server.BlockingType = DnsServerBlockingType.CustomAddress;
        Server.CustomBlockingARecords = [new DnsARecordData(IPAddress.Parse("192.0.2.53"))];
        Server.CustomBlockingAAAARecords = [new DnsAAAARecordData(IPAddress.Parse("2001:db8::53"))];

        DnsDatagram a = await Harness.QueryAsync(name);
        DnsDatagram aaaa = await Harness.QueryAsync(name, DnsResourceRecordType.AAAA);

        Assert.Equal(DnsResponseCode.NoError, a.RCODE);
        Assert.Equal(IPAddress.Parse("192.0.2.53"), ResolutionTests.AddressOf(Assert.Single(a.Answer)));
        Assert.Equal(IPAddress.Parse("2001:db8::53"), ResolutionTests.AddressOf(Assert.Single(aaaa.Answer)));
        Assert.Equal(0, Harness.Upstream.QueriesFor(name));
    }

    [Fact]
    public async Task CustomAddressStyle_WithNoAddresses_AnswersEmptyWithTheBlockedSoa()
    {
        Server.BlockingType = DnsServerBlockingType.CustomAddress;
        Server.CustomBlockingARecords = [];
        Server.CustomBlockingAAAARecords = [];

        DnsDatagram response = await Harness.QueryAsync(BlockedZone);

        Assert.Equal(DnsResponseCode.NoError, response.RCODE);
        Assert.Empty(response.Answer);
        DnsResourceRecord soa = Assert.Single(response.Authority);
        Assert.Equal(DnsResourceRecordType.SOA, soa.Type);
        Assert.Equal(BlockedZone, soa.Name);
    }

    [Fact]
    public async Task TxtQuery_ForABlockedZoneName_ReportsTheBlockedDomain()
    {
        DnsDatagram response = await Harness.QueryAsync("sub." + BlockedZone, DnsResourceRecordType.TXT);

        Assert.Equal(DnsResponseCode.NoError, response.RCODE);
        DnsResourceRecord txt = Assert.Single(response.Answer);
        Assert.Equal(DnsResourceRecordType.TXT, txt.Type);
        Assert.Equal("source=blocked-zone; domain=" + BlockedZone, ((DnsTXTRecordData)txt.RDATA).GetText());
    }

    [Fact]
    public async Task TxtQuery_ForABlockListName_ReportsTheListAndDomain()
    {
        DnsDatagram response = await Harness.QueryAsync("sub." + Listed, DnsResourceRecordType.TXT);

        DnsResourceRecord txt = Assert.Single(response.Answer);
        Assert.Equal(
            "source=block-list-zone; blockListUrl=" + _running.BlockListUri.AbsoluteUri + "; domain=" + Listed,
            ((DnsTXTRecordData)txt.RDATA).GetText()
        );
    }

    [Fact]
    public async Task TxtQuery_WithReportsOff_IsBlockedLikeAnyOtherType()
    {
        Server.AllowTxtBlockingReport = false;

        DnsDatagram response = await Harness.QueryAsync(BlockedZone, DnsResourceRecordType.TXT);

        Assert.Equal(DnsResponseCode.NxDomain, response.RCODE);
        Assert.Empty(response.Answer);
    }

    // Records current behavior: a blocked answer sets RA to the opposite of the TXT report setting,
    // so with reports on (the default) it tells the client recursion is unavailable.
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task BlockedAnswer_RecursionAvailable_IsTheInverseOfTxtReports(bool reports, bool recursionAvailable)
    {
        Server.AllowTxtBlockingReport = reports;

        DnsDatagram fromZone = await Harness.QueryAsync(BlockedZone);
        DnsDatagram fromList = await Harness.QueryAsync(Listed);

        Assert.Equal(recursionAvailable, fromZone.RecursionAvailable);
        Assert.Equal(recursionAvailable, fromList.RecursionAvailable);
    }

    [Theory]
    [InlineData(AllowedUnderBlockedZone, "198.51.100.20")]
    [InlineData("deep." + AllowedUnderBlockedZone, "198.51.100.21")]
    [InlineData(AllowedUnderListed, "198.51.100.22")]
    public async Task AllowRule_OverridesABlockOnAParentDomain(string name, string upstreamAddress)
    {
        Harness.Upstream.SetAddress(name, upstreamAddress);

        DnsDatagram response = await Harness.QueryAsync(name);

        Assert.Equal(DnsResponseCode.NoError, response.RCODE);
        Assert.Equal(IPAddress.Parse(upstreamAddress), ResolutionTests.AddressOf(Assert.Single(response.Answer)));
        Assert.Equal(1, Harness.Upstream.QueriesFor(name));
    }

    [Fact]
    public async Task BlockingOff_ForwardsBlockedNames()
    {
        const string name = "off." + BlockedZone;
        Harness.Upstream.SetAddress(name, "198.51.100.30");
        Server.EnableBlocking = false;

        try
        {
            DnsDatagram response = await Harness.QueryAsync(name);

            Assert.Equal(IPAddress.Parse("198.51.100.30"), ResolutionTests.AddressOf(Assert.Single(response.Answer)));
        }
        finally
        {
            Server.EnableBlocking = true;
        }
    }

    [Fact]
    public async Task TemporaryPause_ForwardsBlockedNames_ThenBlockingResumes()
    {
        const string name = "paused." + Listed;
        Harness.Upstream.SetAddress(name, "198.51.100.31", ttl: 3600);
        BlockListZoneManager manager = Server.BlockListZoneManager;

        try
        {
            manager.TemporaryDisableBlocking(1, new IPEndPoint(IPAddress.Loopback, 0), "e2e");

            Assert.False(Server.EnableBlocking);
            TimeSpan left = manager.TemporaryDisableBlockingTill - DateTime.UtcNow;
            Assert.InRange(left, TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(1));

            DnsDatagram paused = await Harness.QueryAsync(name);
            Assert.Equal(IPAddress.Parse("198.51.100.31"), ResolutionTests.AddressOf(Assert.Single(paused.Answer)));

            // The shortest pause is a minute, so fire the timer that ends it instead of waiting.
            PauseTimer(manager).Change(0, Timeout.Infinite);
            await DnsRequest.WaitUntilAsync(() => Server.EnableBlocking, "the pause to end");

            // The answer from the pause is still cached, and blocking is checked before the cache.
            DnsDatagram resumed = await Harness.QueryAsync(name);
            Assert.Equal(DnsResponseCode.NxDomain, resumed.RCODE);
            Assert.Empty(resumed.Answer);
            Assert.Equal(1, Harness.Upstream.QueriesFor(name));
        }
        finally
        {
            Server.EnableBlocking = true;
        }
    }

    private static Timer PauseTimer(BlockListZoneManager manager)
    {
        FieldInfo? field = typeof(BlockListZoneManager).GetField(
            "_temporaryDisableBlockingTimer",
            BindingFlags.NonPublic | BindingFlags.Instance
        );
        return field?.GetValue(manager) as Timer ?? throw new InvalidOperationException("No pause timer.");
    }

    public sealed class Running : IAsyncLifetime
    {
        private LoopbackServer? _harness;

        internal LoopbackServer Harness => _harness ?? throw new InvalidOperationException("Not initialized.");

        public Uri BlockListUri => new(Harness.Folder.PathOf("block.txt"));

        public Uri AllowListUri => new(Harness.Folder.PathOf("allow.txt"));

        public async ValueTask InitializeAsync()
        {
            _harness = await LoopbackServer.StartAsync();
            DnsServer server = _harness.Server;

            // Upstream answers for every blocked name, so a forwarded query can't pass for a block.
            foreach (string name in BlockedNameList)
                _harness.Upstream.SetAddress(name, "198.51.100.99");

            Assert.True(server.BlockedZoneManager.BlockZone(BlockedZone));
            Assert.True(server.AllowedZoneManager.AllowZone(AllowedUnderBlockedZone));

            CancellationToken cancellationToken = TestContext.Current.CancellationToken;
            await File.WriteAllLinesAsync(BlockListUri.LocalPath, ["# block list", Listed], cancellationToken);
            await File.WriteAllLinesAsync(AllowListUri.LocalPath, [AllowedUnderListed], cancellationToken);

            BlockListZoneManager manager = server.BlockListZoneManager;
            manager.BlockListUpdateIntervalHours = 0;
            manager.BlockListUrls = [BlockListUri.AbsoluteUri, "!" + AllowListUri.AbsoluteUri];
            manager.ForceUpdateBlockLists();

            await DnsRequest.WaitUntilAsync(
                () => manager.Query(DnsRequest.For(Listed)) is not null
                    && manager.IsAllowed(DnsRequest.For(AllowedUnderListed)),
                "the built-in block lists to load"
            );
        }

        public async ValueTask DisposeAsync()
        {
            if (_harness is not null)
                await _harness.DisposeAsync();
        }
    }
}
