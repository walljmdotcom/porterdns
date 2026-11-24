using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using DnsServerCore.Blocking;
using Xunit;

namespace DnsServerCore.Tests.Blocking;

/// <summary>
/// The core blocking engine: how a list's lines and a person's rules are read, and which one wins for a name. These
/// also hold the fixes to what upstream's parsers got wrong.
/// </summary>
public sealed class BlockingEngineTests
{
    private const long Everyone = 1;
    private const long Kids = 2;

    public static TheoryData<string, string, bool> HostsLines =>
        new(
            // Upstream refused a name outside ASCII. This engine lists it in its ASCII form.
            HostsFormatCases.All
                .Where(static c => !c.Line.Contains('ü'))
                .Select(static c => (c.Line, c.Domain, c.Listed))
        );

    /// <summary>Hosts and plain lines list what upstream's parser listed.</summary>
    [Theory]
    [MemberData(nameof(HostsLines))]
    public void AHostsOrPlainLine_ListsWhatUpstreamListed(string line, string domain, bool listed)
    {
        ParsedBlockList list = Parse(line);
        Assert.Equal(listed, list.Names.TryMatch(domain.ToLowerInvariant(), out string? entry) && (entry == domain));
    }

    [Theory]
    [InlineData("||ads.example^", "ads.example", "Name", false)]
    [InlineData("||Ads.Example^", "ads.example", "Name", false)]
    [InlineData("||ads.example^$document", "ads.example", "Name", false)]
    [InlineData("||ads.example", "ads.example", "Name", false)]
    [InlineData("||*.ads.example^", "ads.example", "Name", true)]
    [InlineData("@@||good.example^", "good.example", "Exception", false)]
    [InlineData("*.wild.example", "wild.example", "Name", true)]
    [InlineData("0.0.0.0 host.example", "host.example", "Name", false)]
    [InlineData("bücher.example", "xn--bcher-kva.example", "Name", false)]
    [InlineData(@"(^|\.)ads[0-9]+\.example$", @"(^|\.)ads[0-9]+\.example$", "Pattern", false)]
    public void ALine_IsReadAs(string line, string value, string kind, bool subdomainsOnly)
    {
        ListLine expected = new(Enum.Parse<ListLineKind>(kind), value, subdomainsOnly);
        Assert.Equal(expected, BlockingNames.ParseLine(line));
    }

    [Theory]
    [InlineData("")]
    [InlineData("# comment")]
    [InlineData("! comment")]
    [InlineData("||^")]
    [InlineData("||ads.example^$third-party")]
    [InlineData("example.com##.banner")]
    [InlineData("0.0.0.0")]
    [InlineData("0.0.0.0 192.0.2.1")]
    [InlineData("not-an-ip host.example")]
    [InlineData("(unclosed")]
    [InlineData(@"(?<=look)behind\.example")]
    public void ALineThatNamesNothing_IsPassedOver(string line)
    {
        Assert.Equal(ListLineKind.Nothing, BlockingNames.ParseLine(line).Kind);
    }

    [Fact]
    public void AList_CountsItsEntries_NamesItsFormat_AndReadsItsTitle()
    {
        ParsedBlockList adblock =
            Parse("! Title: Example Ads", "||a.example^", "||b.example^", "@@||ok.a.example^", "c.example");
        Assert.Equal("Example Ads", adblock.Title);
        Assert.Equal(BlockListFormat.Adblock, adblock.Format);
        Assert.Equal(3, adblock.EntryCount);

        Assert.Equal(BlockListFormat.Hosts, Parse("# Title: H", "0.0.0.0 a.example", "0.0.0.0 b.example").Format);
        Assert.Equal(BlockListFormat.Domains, Parse("a.example", "b.example", "a.example").Format);
        Assert.Equal(1, Parse("a.example", "A.Example.").EntryCount);

        ParsedBlockList regex = Parse(@"^ads\d+\.", @"tracker\.[a-z]+$  ");
        Assert.Equal(BlockListFormat.Regex, regex.Format);
        Assert.True(regex.TryMatch("ads12.example", out string? rule));
        Assert.Equal(@"^ads\d+\.", rule);
        Assert.True(regex.TryMatch("x.tracker.net", out _));
        Assert.Null(Parse("a.example").Title);
    }

    [Fact]
    public void AListedDomain_CoversItsSubdomains_AndAStarInAListMeansTheSame()
    {
        ParsedBlockList list = Parse("ads.example", "*.star.example", "||*.adblock-star.example^");

        Assert.True(list.TryMatch("ads.example", out string? rule));
        Assert.Equal("ads.example", rule);
        Assert.True(list.TryMatch("a.b.ads.example", out _));
        Assert.False(list.TryMatch("notads.example", out _));
        Assert.False(list.TryMatch("example", out _));

        Assert.True(list.TryMatch("star.example", out _));
        Assert.True(list.TryMatch("a.star.example", out _));
        Assert.True(list.TryMatch("a.adblock-star.example", out rule));
        Assert.Equal("adblock-star.example", rule);
    }

    [Fact]
    public void WithNoRule_AGroupsLists_Decide_AndAnAllowListOrExceptionBeatsABlockList()
    {
        BlockingSnapshot snapshot = new(
            [],
            [
                List(10, BlockingAction.Block, "ads.example", "||tracker.example^", "@@||ok.tracker.example^"),
                List(11, BlockingAction.Allow, "good.ads.example"),
                List(12, BlockingAction.Block, "kids-only.example"),
            ],
            Groups((Everyone, [10, 11]), (Kids, [10, 12]))
        );

        Assert.Equal(ListBlocks(10, "ads.example"), snapshot.Decide("x.ads.example", Everyone, null));
        Assert.Equal(ListAllows(11, "good.ads.example"), snapshot.Decide("good.ads.example", Everyone, null));
        Assert.Equal(ListAllows(10, "@@||ok.tracker.example^"), snapshot.Decide("ok.tracker.example", Everyone, null));
        Assert.True(snapshot.Decide("tracker.example", Everyone, null).Blocked);

        // Kids doesn't use the allow list, and Everyone doesn't use the kids' list.
        Assert.True(snapshot.Decide("good.ads.example", Kids, null).Blocked);
        Assert.True(snapshot.Decide("kids-only.example", Kids, null).Blocked);
        Assert.Equal(BlockingVerdict.NoMatch, snapshot.Decide("kids-only.example", Everyone, null));
        Assert.Equal(BlockingVerdict.NoMatch, snapshot.Decide("plain.example", Everyone, null));
        Assert.Equal(BlockingVerdict.NoMatch, snapshot.Decide("ads.example", 99, null));
    }

    /// <summary>
    /// Rules beat lists, the narrowest scope wins, and at one scope an allow beats a block, so "block for this device"
    /// still blocks a name everyone is allowed.
    /// </summary>
    [Fact]
    public void RulesBeatLists_TheNarrowestScopeWins_AndAllowWinsATie()
    {
        BlockingSnapshot snapshot = new(
            [
                Rule(1, BlockingAction.Allow, "ads.example"),
                Rule(2, BlockingAction.Block, "ads.example", group: Kids),
                Rule(3, BlockingAction.Allow, "ads.example", device: "tablet"),
                Rule(4, BlockingAction.Block, "site.example"),
                Rule(5, BlockingAction.Allow, "site.example"),
                Rule(6, BlockingAction.Block, "*.cdn.example", device: "tablet"),
                Rule(7, BlockingAction.Block, @"^ad[0-9]+\.", BlockingRuleKind.Pattern),
                Rule(8, BlockingAction.Block, "(not a pattern", BlockingRuleKind.Pattern),
                Rule(9, BlockingAction.Block, "not a domain"),
            ],
            [List(10, BlockingAction.Block, "ads.example", "free.example")],
            Groups((Everyone, [10]), (Kids, [10]))
        );

        // The everyone allow beats the list for Everyone, the group block beats it for Kids, and the device allow
        // beats the group block.
        Assert.Equal(RuleAllows(1, "ads.example"), snapshot.Decide("ads.example", Everyone, "laptop"));
        Assert.Equal(RuleBlocks(2, "ads.example"), snapshot.Decide("a.ads.example", Kids, "phone"));
        Assert.Equal(RuleAllows(3, "ads.example"), snapshot.Decide("ads.example", Kids, "tablet"));

        // Allow and block at one scope: allow.
        Assert.Equal(5, snapshot.Decide("site.example", Everyone, null).RuleId);
        Assert.False(snapshot.Decide("site.example", Everyone, null).Blocked);

        Assert.Equal(RuleBlocks(6, "*.cdn.example"), snapshot.Decide("img.cdn.example", Everyone, "tablet"));
        Assert.Equal(BlockingVerdict.NoMatch, snapshot.Decide("cdn.example", Everyone, "tablet"));
        Assert.Equal(BlockingVerdict.NoMatch, snapshot.Decide("img.cdn.example", Everyone, "laptop"));

        // A pattern rule's verdict says so, which the query log records.
        Assert.Equal(
            RuleBlocks(7, @"^ad[0-9]+\.") with { Pattern = true },
            snapshot.Decide("ad42.example", Everyone, null)
        );
        Assert.True(snapshot.Decide("free.example", Everyone, null).Blocked);
    }

    [Fact]
    public void MatchingLists_NamesEveryListThatHasTheName_UsedOrNot()
    {
        BlockingSnapshot snapshot = new(
            [],
            [
                List(10, BlockingAction.Block, "ads.example"),
                List(11, BlockingAction.Block, "||ads.example^", "@@||ok.ads.example^"),
                List(12, BlockingAction.Block, "other.example"),
            ],
            Groups((Everyone, [10]))
        );

        Assert.Equal([(10L, "ads.example", false), (11L, "ads.example", false)], Matches(snapshot, "x.ads.example"));
        Assert.Contains((11L, "ok.ads.example", true), Matches(snapshot, "ok.ads.example"));
        Assert.Empty(BlockingSnapshot.Empty.MatchingLists("ads.example"));
        Assert.Equal(BlockingVerdict.NoMatch, BlockingSnapshot.Empty.Decide("ads.example", Everyone, "tablet"));
    }

    private static BlockingVerdict ListBlocks(long listId, string rule) =>
        new(true, BlockingSource.List, null, listId, rule);

    private static BlockingVerdict ListAllows(long listId, string rule) =>
        new(false, BlockingSource.List, null, listId, rule);

    private static BlockingVerdict RuleBlocks(long ruleId, string rule) =>
        new(true, BlockingSource.Rule, ruleId, null, rule);

    private static BlockingVerdict RuleAllows(long ruleId, string rule) =>
        new(false, BlockingSource.Rule, ruleId, null, rule);

    private static IEnumerable<(long, string, bool)> Matches(BlockingSnapshot snapshot, string name) =>
        snapshot.MatchingLists(name).Select(static m => (m.List.Id, m.Rule, m.Exception)).Order();

    private static ParsedBlockList Parse(params string[] lines) =>
        ParsedBlockList.Parse(new StringReader(string.Join('\n', lines)));

    private static BlockingList List(long id, BlockingAction action, params string[] lines) =>
        new(id, "list " + id, action, Parse(lines));

    private static BlockingRule Rule(
        long id,
        BlockingAction action,
        string value,
        BlockingRuleKind kind = BlockingRuleKind.Domain,
        long? group = null,
        string? device = null
    ) =>
        new(id, action, kind, value, group, device);

    private static Dictionary<long, IReadOnlyCollection<long>> Groups(params (long Group, long[] Lists)[] groups) =>
        groups.ToDictionary(static g => g.Group, static g => (IReadOnlyCollection<long>)g.Lists);
}
