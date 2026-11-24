#nullable enable

using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace DnsServerCore.Blocking;

internal enum BlockingAction
{
    Block,
    Allow,
}

internal enum BlockingRuleKind
{
    /// <summary>A domain: the name and every name under it, or with <c>*.</c> only those under it.</summary>
    Domain,

    /// <summary>A regular expression over the lower-case name.</summary>
    Pattern,
}

/// <summary>
/// A rule a person made. It applies to everyone when it names no group and no device, and otherwise to that group's
/// devices or that one device.
/// </summary>
/// <param name="Value">A domain as <see cref="ListLine.Text"/> writes it, or a pattern.</param>
internal sealed record BlockingRule(
    long Id,
    BlockingAction Action,
    BlockingRuleKind Kind,
    string Value,
    long? GroupId,
    string? DeviceId
);

/// <summary>A list in use: its parsed download and whether it blocks or allows what it names.</summary>
internal sealed record BlockingList(long Id, string Name, BlockingAction Action, ParsedBlockList Content);

/// <summary>What decided a name.</summary>
internal enum BlockingSource
{
    Rule,
    List,
}

/// <summary>
/// The answer for one name: blocked or not, and the rule or list line that said so. Nothing matched when
/// <see cref="Source"/> is null, and the name is then not blocked.
/// </summary>
/// <param name="Rule">The rule's value or the list's line.</param>
/// <param name="Pattern">True when a pattern rule decided, false for a domain rule or a list.</param>
internal readonly record struct BlockingVerdict(
    bool Blocked,
    BlockingSource? Source,
    long? RuleId,
    long? ListId,
    string? Rule,
    bool Pattern = false
)
{
    public static readonly BlockingVerdict NoMatch = new(false, null, null, null, null);
}

/// <summary>
/// Everything blocking decides from, compiled once and never changed, so the query path reads it with no lock. A
/// change to a rule, a list, or a group builds a new one.
/// </summary>
/// <remarks>
/// Rules beat lists. Between rules the narrowest scope wins: the device's own, then its group's, then everyone's. At
/// one scope an allow beats a block. Among a group's lists, an allow list or an Adblock exception beats a block list.
/// </remarks>
internal sealed class BlockingSnapshot
{
    public static readonly BlockingSnapshot Empty = new([], [], new Dictionary<long, IReadOnlyCollection<long>>());

    private readonly RuleSet _everyone = new();
    private readonly Dictionary<long, RuleSet> _byGroup = [];
    private readonly Dictionary<string, RuleSet> _byDevice = new(StringComparer.Ordinal);
    private readonly Dictionary<long, BlockingList> _lists = [];
    private readonly Dictionary<long, BlockingList[]> _groupLists = [];

    /// <param name="rules">Every rule. One whose domain or pattern can't be read is left out.</param>
    /// <param name="lists">The lists that are turned on.</param>
    /// <param name="groupLists">Each group's list IDs. An ID that isn't in <paramref name="lists"/> is ignored.</param>
    public BlockingSnapshot(
        IEnumerable<BlockingRule> rules,
        IEnumerable<BlockingList> lists,
        IReadOnlyDictionary<long, IReadOnlyCollection<long>> groupLists
    )
    {
        foreach (BlockingRule rule in rules)
        {
            RuleSet set =
                rule.DeviceId is string deviceId ? SetFor(_byDevice, deviceId)
                : rule.GroupId is long groupId ? SetFor(_byGroup, groupId)
                : _everyone;

            set.Add(rule);
        }

        foreach (BlockingList list in lists)
            _lists[list.Id] = list;

        foreach ((long groupId, IReadOnlyCollection<long> listIds) in groupLists)
        {
            List<BlockingList> used = [];
            foreach (long listId in listIds)
            {
                if (_lists.TryGetValue(listId, out BlockingList? list))
                    used.Add(list);
            }

            _groupLists[groupId] = [.. used];
        }
    }

    public IReadOnlyCollection<BlockingList> Lists => _lists.Values;

    /// <summary>Decides one name for a device.</summary>
    /// <param name="name">The name asked for, in lower case with no trailing dot.</param>
    /// <param name="groupId">The group the device is in.</param>
    /// <param name="deviceId">The device, or null for a client the device registry doesn't know.</param>
    public BlockingVerdict Decide(ReadOnlySpan<char> name, long groupId, string? deviceId)
    {
        BlockingVerdict verdict;
        if (
            (deviceId is not null)
            && _byDevice.TryGetValue(deviceId, out RuleSet? device)
            && device.TryMatch(name, out verdict)
        )
        {
            return verdict;
        }

        if (_byGroup.TryGetValue(groupId, out RuleSet? group) && group.TryMatch(name, out verdict))
            return verdict;

        if (_everyone.TryMatch(name, out verdict))
            return verdict;

        return DecideByLists(name, groupId);
    }

    /// <summary>The lists that name this name, used by a group or not, each with its matching line.</summary>
    public List<(BlockingList List, string Rule, bool Exception)> MatchingLists(ReadOnlySpan<char> name)
    {
        List<(BlockingList, string, bool)> matches = [];
        foreach (BlockingList list in _lists.Values)
        {
            if (list.Content.Exceptions.TryMatch(name, out string? exception))
                matches.Add((list, exception, true));
            else if (list.Content.TryMatch(name, out string? rule) && (rule is not null))
                matches.Add((list, rule, false));
        }

        return matches;
    }

    private static RuleSet SetFor<TKey>(Dictionary<TKey, RuleSet> sets, TKey key)
        where TKey : notnull
    {
        if (!sets.TryGetValue(key, out RuleSet? set))
        {
            set = new RuleSet();
            sets.Add(key, set);
        }

        return set;
    }

    private BlockingVerdict DecideByLists(ReadOnlySpan<char> name, long groupId)
    {
        if (!_groupLists.TryGetValue(groupId, out BlockingList[]? lists))
            return BlockingVerdict.NoMatch;

        BlockingVerdict blocked = BlockingVerdict.NoMatch;
        foreach (BlockingList list in lists)
        {
            if (list.Content.Exceptions.TryMatch(name, out string? exception))
                return new BlockingVerdict(false, BlockingSource.List, null, list.Id, "@@||" + exception + "^");

            if (!list.Content.TryMatch(name, out string? rule))
                continue;

            if (list.Action == BlockingAction.Allow)
                return new BlockingVerdict(false, BlockingSource.List, null, list.Id, rule);

            if (blocked.Source is null)
                blocked = new BlockingVerdict(true, BlockingSource.List, null, list.Id, rule);
        }

        return blocked;
    }

    /// <summary>The rules of one scope.</summary>
    private sealed class RuleSet
    {
        private readonly DomainSet _allowNames = new();
        private readonly DomainSet _blockNames = new();
        private readonly Dictionary<string, long> _allowIds = new(StringComparer.Ordinal);
        private readonly Dictionary<string, long> _blockIds = new(StringComparer.Ordinal);
        private readonly List<(BlockingRule Rule, Regex Expression)> _allowPatterns = [];
        private readonly List<(BlockingRule Rule, Regex Expression)> _blockPatterns = [];

        public void Add(BlockingRule rule)
        {
            bool allow = rule.Action == BlockingAction.Allow;

            if (rule.Kind == BlockingRuleKind.Pattern)
            {
                if (BlockingNames.TryCompile(rule.Value) is Regex expression)
                    (allow ? _allowPatterns : _blockPatterns).Add((rule, expression));

                return;
            }

            ListLine line = BlockingNames.ParseLine(rule.Value);
            if (line.Kind != ListLineKind.Name)
                return;

            if ((allow ? _allowNames : _blockNames).Add(line))
                (allow ? _allowIds : _blockIds)[line.Text] = rule.Id;
        }

        public bool TryMatch(ReadOnlySpan<char> name, out BlockingVerdict verdict)
        {
            // Allow first: at one scope an allow beats a block.
            if (TryMatch(name, _allowNames, _allowIds, _allowPatterns, blocked: false, out verdict))
                return true;

            return TryMatch(name, _blockNames, _blockIds, _blockPatterns, blocked: true, out verdict);
        }

        private static bool TryMatch(
            ReadOnlySpan<char> name,
            DomainSet names,
            Dictionary<string, long> ids,
            List<(BlockingRule Rule, Regex Expression)> patterns,
            bool blocked,
            out BlockingVerdict verdict
        )
        {
            if (names.TryMatch(name, out string? entry))
            {
                verdict = new BlockingVerdict(blocked, BlockingSource.Rule, ids[entry], null, entry);
                return true;
            }

            foreach ((BlockingRule rule, Regex expression) in patterns)
            {
                if (expression.IsMatch(name))
                {
                    verdict = new BlockingVerdict(blocked, BlockingSource.Rule, rule.Id, null, rule.Value, true);
                    return true;
                }
            }

            verdict = default;
            return false;
        }
    }
}
