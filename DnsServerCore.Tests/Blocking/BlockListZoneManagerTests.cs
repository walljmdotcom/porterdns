using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using DnsServerCore.Dns;
using DnsServerCore.Dns.ZoneManagers;
using DnsServerCore.Tests.Config;
using TechnitiumLibrary.Net.Dns;
using TechnitiumLibrary.Net.Dns.ResourceRecords;
using Xunit;

namespace DnsServerCore.Tests.Blocking;

/// <summary>
/// The server's built-in block list: one block list and one allow list ("!" prefix) loaded from
/// local files, holding every line from the case tables.
/// </summary>
public sealed class BlockListZoneManagerTests : IClassFixture<BlockListZoneManagerTests.Lists>
{
    public enum Decision
    {
        None,
        Blocked,
        Allowed,
    }

    private static readonly (string Line, string Domain, Decision Decision)[] AdblockCases =
    [
        ("||adblock.test^", "adblock.test", Decision.Blocked),
        ("||adblock-parent.test^", "deep.sub.adblock-parent.test", Decision.Blocked),
        ("||adblock-no-caret.test", "adblock-no-caret.test", Decision.Blocked),
        ("||Adblock-Upper.TEST^", "adblock-upper.test", Decision.Blocked),
        ("||adblock-doc.test^$doc", "adblock-doc.test", Decision.Blocked),
        ("||adblock-document.test^$document", "adblock-document.test", Decision.Blocked),
        ("||adblock-all.test^$all", "adblock-all.test", Decision.Blocked),
        ("  ||adblock-indented.test^", "adblock-indented.test", Decision.Blocked),
        ("||adblock-third-party.test^$third-party", "adblock-third-party.test", Decision.None),
        ("||adblock-important.test^$important", "adblock-important.test", Decision.None),
        ("||adblock-separator.test^|", "adblock-separator.test", Decision.None),
        ("||adblock-path-caret.test^/ads", "adblock-path-caret.test", Decision.None),
        ("||adblock-path.test/ads.js", "adblock-path.test", Decision.None),
        ("||adblock-bad!char.test^", "adblock-bad!char.test", Decision.None),
        // Records current behavior: an empty domain passes validation and blocks the root name.
        ("||^", "", Decision.Blocked),
        ("|http://adblock-url.test/", "adblock-url.test", Decision.None),
        ("/adblock-regex\\.test/", "adblock-regex.test", Decision.None),
        ("adblock-cosmetic.test##.banner", "adblock-cosmetic.test", Decision.None),
        ("[Adblock Plus 2.0]", "plus", Decision.None),
        ("! ||adblock-comment.test^", "adblock-comment.test", Decision.None),
        ("@@||adblock-exception.test^", "adblock-exception.test", Decision.Allowed),
        ("@@||adblock-exception-parent.test^", "sub.adblock-exception-parent.test", Decision.Allowed),
        ("@@||adblock-exception-no-caret.test", "adblock-exception-no-caret.test", Decision.Allowed),
        ("@@||adblock-exception-doc.test^$doc", "adblock-exception-doc.test", Decision.Allowed),
        ("@@||adblock-exception-third.test^$third-party", "adblock-exception-third.test", Decision.None),
    ];

    private readonly Lists _lists;

    public BlockListZoneManagerTests(Lists lists)
    {
        _lists = lists;
    }

    private BlockListZoneManager Manager => _lists.Server.BlockListZoneManager;

    public static TheoryData<string, string, bool> HostsRows() => HostsFormatCases.Rows();

    public static TheoryData<string, string, Decision> AdblockRows()
    {
        TheoryData<string, string, Decision> rows = [];
        foreach ((string line, string domain, Decision decision) in AdblockCases)
            rows.Add(line, domain, decision);

        return rows;
    }

    [Theory]
    [MemberData(nameof(HostsRows))]
    public void HostsAndPlainLines_BlockTheDomainTheyName(string line, string domain, bool listed)
    {
        bool blocked = Manager.Query(DnsRequest.For(domain)) is not null;
        bool allowed = Manager.IsAllowed(DnsRequest.For(domain));

        Assert.Equal((line, listed, false), (line, blocked, allowed));
    }

    [Theory]
    [MemberData(nameof(AdblockRows))]
    public void AdblockLines_BlockOrAllowTheDomainTheyName(string line, string domain, Decision expected)
    {
        bool blocked = Manager.Query(DnsRequest.For(domain)) is not null;
        bool allowed = Manager.IsAllowed(DnsRequest.For(domain));

        Assert.Equal(
            (line, expected == Decision.Blocked, expected == Decision.Allowed),
            (line, blocked, allowed)
        );
    }

    // Records current behavior: "||*.name^" keeps the "*" label, and no query name walks up to it.
    [Theory]
    [InlineData("adblock-wildcard.test")]
    [InlineData("x.adblock-wildcard.test")]
    public void AdblockWildcardLine_RecordsCurrentBehavior_BlocksNothing(string domain)
    {
        Assert.Null(Manager.Query(DnsRequest.For(domain)));
    }

    [Theory]
    [InlineData("parent-block.test", true)]
    [InlineData("sub.parent-block.test", true)]
    [InlineData("a.b.c.parent-block.test", true)]
    [InlineData("SUB.Parent-Block.TEST", true)]
    [InlineData("xparent-block.test", false)]
    [InlineData("test", false)]
    [InlineData("parent-block.test.other", false)]
    public void BlockedDomain_AlsoBlocksItsSubdomains(string domain, bool blocked)
    {
        Assert.Equal(blocked, Manager.Query(DnsRequest.For(domain)) is not null);
    }

    [Theory]
    [InlineData("allowed-by-list.test", true)]
    [InlineData("sub.allowed-by-list.test", true)]
    [InlineData("SUB.Allowed-By-List.TEST", true)]
    [InlineData("other.test", false)]
    public void AllowListLine_AllowsTheDomainAndItsSubdomains(string domain, bool allowed)
    {
        Assert.Equal(allowed, Manager.IsAllowed(DnsRequest.For(domain)));
        Assert.Null(Manager.Query(DnsRequest.For(domain)));
    }

    // Records current behavior: in an allow list the parser swaps roles, so an "@@||" exception blocks.
    [Fact]
    public void AllowListExceptionLine_RecordsCurrentBehavior_Blocks()
    {
        Assert.NotNull(Manager.Query(DnsRequest.For("blocked-by-allowlist.test")));
        Assert.False(Manager.IsAllowed(DnsRequest.For("blocked-by-allowlist.test")));
    }

    [Fact]
    public void Counts_CoverBothLists()
    {
        Assert.Equal(_lists.ExpectedBlocked, Manager.TotalZonesBlocked);
        Assert.Equal(_lists.ExpectedAllowed, Manager.TotalZonesAllowed);
    }

    [Fact]
    public void NxDomainBlocking_AnswersNxDomainWithSoaAtTheBlockedDomainsParent()
    {
        _lists.Server.BlockingType = DnsServerBlockingType.NxDomain;
        _lists.Server.AllowTxtBlockingReport = false;

        DnsDatagram? response = Manager.Query(DnsRequest.For("deep.sub.parent-block.test"));

        Assert.NotNull(response);
        Assert.Equal(DnsResponseCode.NxDomain, response.RCODE);
        Assert.Empty(response.Answer);
        DnsResourceRecord soa = Assert.Single(response.Authority);
        Assert.Equal(DnsResourceRecordType.SOA, soa.Type);
        Assert.Equal("test", soa.Name);
        Assert.Equal(_lists.Server.BlockingAnswerTtl, soa.TTL);
    }

    [Theory]
    [InlineData(DnsResourceRecordType.A, "0.0.0.0")]
    [InlineData(DnsResourceRecordType.AAAA, "::")]
    public void AnyAddressBlocking_AnswersTheUnspecifiedAddress(DnsResourceRecordType type, string address)
    {
        _lists.Server.BlockingType = DnsServerBlockingType.AnyAddress;
        _lists.Server.AllowTxtBlockingReport = false;

        DnsDatagram? response = Manager.Query(DnsRequest.For("sub.parent-block.test", type));

        Assert.NotNull(response);
        Assert.Equal(DnsResponseCode.NoError, response.RCODE);
        DnsResourceRecord answer = Assert.Single(response.Answer);
        Assert.Equal("sub.parent-block.test", answer.Name);
        Assert.Equal(IPAddress.Parse(address), AddressOf(answer));
    }

    [Fact]
    public void CustomAddressBlocking_AnswersTheConfiguredAddress()
    {
        _lists.Server.BlockingType = DnsServerBlockingType.CustomAddress;
        _lists.Server.AllowTxtBlockingReport = false;
        _lists.Server.CustomBlockingARecords = [new DnsARecordData(IPAddress.Parse("192.0.2.10"))];
        _lists.Server.CustomBlockingAAAARecords = [];

        DnsDatagram? a = Manager.Query(DnsRequest.For("parent-block.test"));
        DnsDatagram? aaaa = Manager.Query(DnsRequest.For("sub.parent-block.test", DnsResourceRecordType.AAAA));

        Assert.NotNull(a);
        Assert.Equal(IPAddress.Parse("192.0.2.10"), AddressOf(Assert.Single(a.Answer)));

        // No custom IPv6 address: an empty answer with the SOA at the blocked domain.
        Assert.NotNull(aaaa);
        Assert.Equal(DnsResponseCode.NoError, aaaa.RCODE);
        Assert.Empty(aaaa.Answer);
        Assert.Equal("parent-block.test", Assert.Single(aaaa.Authority).Name);
    }

    [Theory]
    [InlineData("sub.parent-block.test")]
    [InlineData("SUB.Parent-Block.TEST")]
    public void TxtBlockingReport_NamesTheListAndTheBlockedDomain(string domain)
    {
        _lists.Server.BlockingType = DnsServerBlockingType.NxDomain;
        _lists.Server.AllowTxtBlockingReport = true;

        DnsDatagram? response = Manager.Query(DnsRequest.For(domain, DnsResourceRecordType.TXT));

        Assert.NotNull(response);
        Assert.Equal(DnsResponseCode.NoError, response.RCODE);
        DnsResourceRecord txt = Assert.Single(response.Answer);
        Assert.Equal(
            "source=block-list-zone; blockListUrl=" + _lists.BlockListUri.AbsoluteUri + "; domain=parent-block.test",
            ((DnsTXTRecordData)txt.RDATA).GetText()
        );
    }

    [Theory]
    [InlineData("parent-block.test", DnsResourceRecordType.NS, true)]
    [InlineData("sub.parent-block.test", DnsResourceRecordType.NS, false)]
    [InlineData("sub.parent-block.test", DnsResourceRecordType.SOA, true)]
    [InlineData("sub.parent-block.test", DnsResourceRecordType.MX, false)]
    public void OtherTypes_AnswerAtTheBlockedDomain(string domain, DnsResourceRecordType type, bool inAnswer)
    {
        _lists.Server.BlockingType = DnsServerBlockingType.AnyAddress;
        _lists.Server.AllowTxtBlockingReport = false;

        DnsDatagram? response = Manager.Query(DnsRequest.For(domain, type));

        Assert.NotNull(response);
        Assert.Equal(DnsResponseCode.NoError, response.RCODE);
        DnsResourceRecord record = Assert.Single(inAnswer ? response.Answer : response.Authority);
        Assert.Equal("parent-block.test", record.Name);
    }

    private static IPAddress AddressOf(DnsResourceRecord record) => record.RDATA switch
    {
        DnsARecordData a => a.Address,
        DnsAAAARecordData aaaa => aaaa.Address,
        _ => throw new InvalidOperationException("Not an address record: " + record.Type),
    };

    public sealed class Lists : IAsyncLifetime
    {
        private readonly ConfigFolder _folder = new();
        private LogManager? _log;
        private DnsServer? _server;

        public DnsServer Server => _server ?? throw new InvalidOperationException("Not initialized.");

        public Uri BlockListUri => new(_folder.PathOf("block.txt"));

        public Uri AllowListUri => new(_folder.PathOf("allow.txt"));

        public int ExpectedBlocked { get; } =
            HostsFormatCases.All.Where(static c => c.Listed).Select(static c => c.Domain).Distinct().Count()
            + AdblockCases.Count(static c => c.Decision == Decision.Blocked)
            // parent-block.test, the allow list's exception line, and two entries no query name can
            // reach: "*.adblock-wildcard.test" and "adblock-path.test/ads.js", since "/" passes validation.
            + 4;

        public int ExpectedAllowed { get; } = AdblockCases.Count(static c => c.Decision == Decision.Allowed) + 1;

        public async ValueTask InitializeAsync()
        {
            await File.WriteAllLinesAsync(
                BlockListUri.LocalPath,
                [
                    .. HostsFormatCases.Lines,
                    .. AdblockCases.Select(static c => c.Line).Distinct(),
                    "||*.adblock-wildcard.test^",
                    "parent-block.test",
                    "",
                    "\t",
                ],
                TestContext.Current.CancellationToken
            );
            await File.WriteAllLinesAsync(
                AllowListUri.LocalPath,
                ["# allow list", "allowed-by-list.test", "@@||blocked-by-allowlist.test^"],
                TestContext.Current.CancellationToken
            );

            _log = new LogManager(false, _folder.Path);
            _server = ServerConfigCompatibilityTests.NewServer(_folder, _log);

            BlockListZoneManager manager = _server.BlockListZoneManager;
            manager.BlockListUpdateIntervalHours = 0;
            manager.BlockListUrls = ["# a comment entry", BlockListUri.AbsoluteUri, "!" + AllowListUri.AbsoluteUri];
            manager.ForceUpdateBlockLists();

            await DnsRequest.WaitUntilAsync(
                () => manager.Query(DnsRequest.For("parent-block.test")) is not null
                    && manager.IsAllowed(DnsRequest.For("allowed-by-list.test")),
                "the built-in block lists to load"
            );
        }

        public async ValueTask DisposeAsync()
        {
            if (_server is not null)
                await _server.DisposeAsync();

            if (_log is not null)
                await _log.DisposeAsync();

            _folder.Dispose();
        }
    }
}
