using System;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using TechnitiumLibrary.Net.Dns;
using Xunit;

namespace DnsServerCore.Tests.Blocking;

/// <summary>
/// The Advanced Blocking app's list parsers and rule matching: one group holding every kind of list,
/// each list a local file holding every line from its case table.
/// </summary>
public sealed class AdvancedBlockingAppTests : IClassFixture<AdvancedBlockingAppTests.Lists>
{
    private const string Client = "192.0.2.7";

    // A group must name every list property, even when it has no lists.
    private const string NoListUrls = """
        "allowListUrls": [], "blockListUrls": [], "allowedRegex": [], "blockedRegex": [],
        "regexAllowListUrls": [], "regexBlockListUrls": [], "adblockListUrls": []
        """;

    public enum Decision
    {
        None,
        Blocked,
        Allowed,
    }

    private static readonly (string Line, string Domain, Decision Decision)[] AdblockCases =
    [
        ("||app-adblock.test^", "app-adblock.test", Decision.Blocked),
        ("||app-adblock-parent.test^", "deep.sub.app-adblock-parent.test", Decision.Blocked),
        ("||app-adblock-no-caret.test", "app-adblock-no-caret.test", Decision.Blocked),
        ("||app-adblock-doc.test^$doc", "app-adblock-doc.test", Decision.Blocked),
        ("||app-adblock-document.test^$document", "app-adblock-document.test", Decision.Blocked),
        ("||app-adblock-all.test^$all", "app-adblock-all.test", Decision.Blocked),
        ("  ||app-adblock-indented.test^", "app-adblock-indented.test", Decision.Blocked),
        ("||app-adblock-third-party.test^$third-party", "app-adblock-third-party.test", Decision.None),
        ("||app-adblock-important.test^$important", "app-adblock-important.test", Decision.None),
        ("||app-adblock-separator.test^|", "app-adblock-separator.test", Decision.None),
        ("||app-adblock-path-caret.test^/ads", "app-adblock-path-caret.test", Decision.None),
        ("||app-adblock-path.test/ads.js", "app-adblock-path.test", Decision.None),
        ("||app-adblock-bad!char.test^", "app-adblock-bad!char.test", Decision.None),
        ("|http://app-adblock-url.test/", "app-adblock-url.test", Decision.None),
        ("/app-adblock-regex\\.test/", "app-adblock-regex.test", Decision.None),
        ("app-adblock-cosmetic.test##.banner", "app-adblock-cosmetic.test", Decision.None),
        ("[Adblock Plus 2.0]", "plus", Decision.None),
        ("! ||app-adblock-comment.test^", "app-adblock-comment.test", Decision.None),
        ("0.0.0.0 app-adblock-hosts.test", "app-adblock-hosts.test", Decision.None),
        ("app-adblock-plain.test", "app-adblock-plain.test", Decision.None),
        ("@@||app-adblock-exception.test^", "app-adblock-exception.test", Decision.Allowed),
        ("@@||app-adblock-exception-parent.test^", "sub.app-adblock-exception-parent.test", Decision.Allowed),
        ("@@||app-adblock-exception-no-caret.test", "app-adblock-exception-no-caret.test", Decision.Allowed),
        ("@@||app-adblock-exception-doc.test^$doc", "app-adblock-exception-doc.test", Decision.Allowed),
        ("@@||app-adblock-exception-third.test^$third-party", "app-adblock-exception-third.test", Decision.None),

        // Records current behavior: an empty domain passes validation and blocks the root name.
        ("||^", "", Decision.Blocked),

        // Records current behavior: unlike the server's parser, this one keeps the case of the line,
        // and lookups are lowercase, so a rule with an uppercase letter never matches.
        ("||App-Adblock-Upper.TEST^", "app-adblock-upper.test", Decision.None),
        ("@@||App-Exception-Upper.TEST^", "app-exception-upper.test", Decision.None),

        // Records current behavior: "||*.name^" keeps the "*" label, and no query name walks up to it.
        ("||*.app-adblock-wildcard.test^", "app-adblock-wildcard.test", Decision.None),
        ("||*.app-adblock-wildcard.test^", "x.app-adblock-wildcard.test", Decision.None),
    ];

    private static readonly (string Line, string Domain, bool Blocked)[] RegexCases =
    [
        ("^regex-start\\.", "regex-start.test", true),
        ("^regex-start\\.", "x.regex-start.test", false),
        ("(^|\\.)regex-suffix\\.test$", "regex-suffix.test", true),
        ("(^|\\.)regex-suffix\\.test$", "a.b.regex-suffix.test", true),
        ("(^|\\.)regex-suffix\\.test$", "regex-suffix.test.other", false),
        ("REGEX-CASE\\.test$", "sub.regex-case.test", true),
        ("   ^regex-indented\\.", "regex-indented.test", true),
        ("# ^regex-comment\\.", "regex-comment.test", false),
        ("([regex-malformed", "regex-malformed.test", false),

        // Records current behavior: trailing whitespace stays in the pattern.
        ("^regex-trailing\\.test$   ", "regex-trailing.test", false),
    ];

    private readonly Lists _lists;

    public AdvancedBlockingAppTests(Lists lists)
    {
        _lists = lists;
    }

    private AdvancedBlockingHarness App => _lists.Harness;

    public static TheoryData<string, string, bool> HostsRows() => HostsFormatCases.Rows();

    public static TheoryData<string, string, Decision> AdblockRows()
    {
        TheoryData<string, string, Decision> rows = [];
        foreach ((string line, string domain, Decision decision) in AdblockCases)
            rows.Add(line, domain, decision);

        return rows;
    }

    public static TheoryData<string, string, bool> RegexRows()
    {
        TheoryData<string, string, bool> rows = [];
        foreach ((string line, string domain, bool blocked) in RegexCases)
            rows.Add(line, domain, blocked);

        return rows;
    }

    [Theory]
    [MemberData(nameof(HostsRows))]
    public async Task BlockListLines_BlockTheDomainTheyName(string line, string domain, bool listed)
    {
        bool blocked = await App.IsBlockedAsync(domain, Client);
        bool allowed = await App.IsAllowedAsync(domain, Client);

        Assert.Equal((line, listed, false), (line, blocked, allowed));
    }

    [Theory]
    [MemberData(nameof(AdblockRows))]
    public async Task AdblockListLines_BlockOrAllowTheDomainTheyName(string line, string domain, Decision expected)
    {
        bool blocked = await App.IsBlockedAsync(domain, Client);
        bool allowed = await App.IsAllowedAsync(domain, Client);

        Assert.Equal(
            (line, expected == Decision.Blocked, expected == Decision.Allowed),
            (line, blocked, allowed)
        );
    }

    [Theory]
    [MemberData(nameof(RegexRows))]
    public async Task RegexListLines_BlockMatchingDomains(string line, string domain, bool expected)
    {
        bool blocked = await App.IsBlockedAsync(domain, Client);

        Assert.Equal((line, expected), (line, blocked));
    }

    [Fact]
    public void MalformedRegexLine_IsLoggedAndSkipped()
    {
        Assert.Contains(App.Server.Log, static message => message.Contains("([regex-malformed", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("allowed-by-list.test", true)]
    [InlineData("sub.allowed-by-list.test", true)]
    [InlineData("regex-allow.test", true)]
    [InlineData("x.regex-allow.test", false)]
    [InlineData("other.test", false)]
    public async Task AllowLists_AllowWithoutBlocking(string domain, bool allowed)
    {
        Assert.Equal(allowed, await App.IsAllowedAsync(domain, Client));
        Assert.False(await App.IsBlockedAsync(domain, Client));
    }

    [Theory]
    [InlineData("inline-blocked.test", true)]
    [InlineData("sub.inline-blocked.test", true)]
    [InlineData("xinline-blocked.test", false)]
    [InlineData("SUB.Inline-Blocked.TEST", true)]
    public async Task InlineBlockedDomain_AlsoBlocksItsSubdomains(string domain, bool blocked)
    {
        Assert.Equal(blocked, await App.IsBlockedAsync(domain, Client));
    }

    // The app answers both questions on its own. The server asks IsAllowedAsync first and skips
    // ProcessRequestAsync when it says yes, so allowed wins over blocked.
    [Theory]
    [InlineData("both.test", true, true)]
    [InlineData("keep.parent-both.test", true, true)]
    [InlineData("other.parent-both.test", false, true)]
    public async Task AllowedAndBlocked_AreDecidedSeparately(string domain, bool allowed, bool blocked)
    {
        Assert.Equal(allowed, await App.IsAllowedAsync(domain, Client));
        Assert.Equal(blocked, await App.IsBlockedAsync(domain, Client));
    }

    [Theory]
    [InlineData("10.1.2.3")]
    [InlineData("::1")]
    public async Task ClientOutsideEveryNetwork_GetsNoGroup(string client)
    {
        Assert.False(await App.IsBlockedAsync("inline-blocked.test", client));
        Assert.False(await App.IsAllowedAsync("both.test", client));
    }

    // Records current behavior: without "localEndPointGroupMap" the map stays null until the next
    // load, and any request carrying its local end point throws.
    [Fact]
    public async Task ConfigWithoutLocalEndPointMap_RecordsCurrentBehavior_ThrowsOnRequestWithLocalEndPoint()
    {
        await using AdvancedBlockingHarness app = new();
        await app.InitializeAsync(
            $$"""
            {
              "enableBlocking": true,
              "blockingAnswerTtl": 30,
              "blockListUrlUpdateIntervalHours": 24,
              "blockListUrlUpdateIntervalMinutes": 0,
              "networkGroupMap": { "0.0.0.0/0": "all" },
              "groups": [
                {
                  "name": "all",
                  "allowed": [],
                  "blocked": [ "blocked.test" ],
                  {{NoListUrls}}
                }
              ]
            }
            """
        );

        Assert.True(await app.IsBlockedAsync("blocked.test", Client));

        DnsDatagram request = DnsRequest.ArrivedOn(
            new NameServerAddress(new IPEndPoint(IPAddress.Loopback, 53)),
            "blocked.test"
        );
        await Assert.ThrowsAsync<NullReferenceException>(
            () => app.App.ProcessRequestAsync(request, new IPEndPoint(IPAddress.Parse(Client), 50000))
        );
    }

    [Fact]
    public async Task DisabledApp_DecidesNothing()
    {
        await using AdvancedBlockingHarness app = new();
        await app.InitializeAsync(
            $$"""
            {
              "enableBlocking": false,
              "localEndPointGroupMap": {},
              "networkGroupMap": { "0.0.0.0/0": "all" },
              "groups": [
                {
                  "name": "all",
                  "allowed": [ "allowed.test" ],
                  "blocked": [ "blocked.test" ],
                  {{NoListUrls}}
                }
              ]
            }
            """
        );

        Assert.False(await app.IsBlockedAsync("blocked.test", Client));
        Assert.False(await app.IsAllowedAsync("allowed.test", Client));
    }

    public sealed class Lists : IAsyncLifetime
    {
        internal AdvancedBlockingHarness Harness { get; } = new();

        public async ValueTask InitializeAsync()
        {
            Uri hosts = Harness.WriteList("hosts.txt", HostsFormatCases.Lines);
            Uri allow = Harness.WriteList("allow.txt", ["allowed-by-list.test"]);
            Uri regexBlock = Harness.WriteList("regex-block.txt", RegexCases.Select(static c => c.Line).Distinct());
            Uri regexAllow = Harness.WriteList("regex-allow.txt", ["^regex-allow\\."]);
            Uri adblock = Harness.WriteList("adblock.txt", AdblockCases.Select(static c => c.Line).Distinct());

            await Harness.InitializeAsync(
                $$"""
                {
                  "enableBlocking": true,
                  "blockingAnswerTtl": 30,
                  "blockListUrlUpdateIntervalHours": 24,
                  "blockListUrlUpdateIntervalMinutes": 0,
                  "localEndPointGroupMap": {},
                  "networkGroupMap": { "192.0.2.0/24": "all" },
                  "groups": [
                    {
                      "name": "all",
                      "enableBlocking": true,
                      "allowTxtBlockingReport": false,
                      "blockAsNxDomain": true,
                      "allowed": [ "both.test", "keep.parent-both.test" ],
                      "blocked": [ "inline-blocked.test", "both.test", "parent-both.test" ],
                      "allowListUrls": [ "{{allow.AbsoluteUri}}" ],
                      "blockListUrls": [ "{{hosts.AbsoluteUri}}" ],
                      "allowedRegex": [],
                      "blockedRegex": [],
                      "regexAllowListUrls": [ "{{regexAllow.AbsoluteUri}}" ],
                      "regexBlockListUrls": [ "{{regexBlock.AbsoluteUri}}" ],
                      "adblockListUrls": [ "{{adblock.AbsoluteUri}}" ]
                    }
                  ]
                }
                """
            );

            await DnsRequest.WaitUntilAsync(
                async () => await Harness.IsBlockedAsync("plain.test", Client)
                    && await Harness.IsAllowedAsync("allowed-by-list.test", Client)
                    && await Harness.IsBlockedAsync("regex-start.test", Client)
                    && await Harness.IsAllowedAsync("regex-allow.test", Client)
                    && await Harness.IsBlockedAsync("app-adblock.test", Client),
                "the Advanced Blocking lists to load"
            );
        }

        public ValueTask DisposeAsync() => Harness.DisposeAsync();
    }
}
