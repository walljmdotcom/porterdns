#nullable enable

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Net;
using System.Text.RegularExpressions;
using TechnitiumLibrary.Net.Dns;

namespace DnsServerCore.Blocking;

/// <summary>What one line of a list, or one rule a person typed, says.</summary>
internal enum ListLineKind
{
    /// <summary>A blank line, a comment, or a line DNS has no use for, such as a cosmetic Adblock rule.</summary>
    Nothing,

    /// <summary>A domain name.</summary>
    Name,

    /// <summary>An Adblock exception (<c>@@||name^</c>): a name the list says not to block.</summary>
    Exception,

    /// <summary>A regular expression over the name.</summary>
    Pattern,
}

/// <param name="Value">The name in lower case ASCII with no trailing dot, or the pattern as written.</param>
/// <param name="SubdomainsOnly">For a name written <c>*.name</c>: its subdomains match and the name doesn't.</param>
internal readonly record struct ListLine(ListLineKind Kind, string Value, bool SubdomainsOnly)
{
    public static readonly ListLine Nothing = new(ListLineKind.Nothing, "", false);

    /// <summary>The name as a rule or the web UI shows it, with <c>*.</c> in front for subdomains only.</summary>
    public string Text => SubdomainsOnly ? "*." + Value : Value;
}

/// <summary>
/// Reads the lines block lists and people write: plain domains, hosts lines (<c>0.0.0.0 name</c>), Adblock lines
/// (<c>||name^</c>), and regular expressions.
/// </summary>
internal static class BlockingNames
{
    // Names every hosts file carries for the machine itself, which no list means to block.
    private static readonly HashSet<string> HostsFileNames = new(StringComparer.Ordinal)
    {
        "localhost",
        "localhost.localdomain",
        "local",
        "broadcasthost",
        "ip6-localhost",
        "ip6-loopback",
        "ip6-localnet",
        "ip6-mcastprefix",
        "ip6-allnodes",
        "ip6-allrouters",
        "ip6-allhosts",
    };

    private static readonly char[] Whitespace = [' ', '\t'];

    // What a regular expression has and a domain name doesn't.
    private static readonly SearchValues<char> PatternMarks = SearchValues.Create("\\^$([|+?{");

    /// <summary>
    /// Reads one line. A name is lower-cased, loses a trailing dot, and has to be a valid domain name that isn't an IP
    /// address, the root, or one of a hosts file's own names. A line that is none of the forms is
    /// <see cref="ListLineKind.Nothing"/>.
    /// </summary>
    public static ListLine ParseLine(string line)
    {
        line = line.Trim();
        if ((line.Length == 0) || (line[0] == '#') || (line[0] == '!'))
            return ListLine.Nothing;

        if (line.StartsWith("@@||", StringComparison.Ordinal))
            return Adblock(line.AsSpan(4), ListLineKind.Exception);

        if (line.StartsWith("||", StringComparison.Ordinal))
            return Adblock(line.AsSpan(2), ListLineKind.Name);

        // A hosts line may end in a comment.
        int comment = line.IndexOf(" #", StringComparison.Ordinal);
        if (comment < 0)
            comment = line.IndexOf("\t#", StringComparison.Ordinal);
        if (comment >= 0)
            line = line[..comment].TrimEnd();

        string[] words = line.Split(Whitespace, StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 1)
        {
            if (TryName(words[0], out ListLine name))
                return name with { Kind = ListLineKind.Name };

            return IsPattern(words[0]) ? new ListLine(ListLineKind.Pattern, words[0], false) : ListLine.Nothing;
        }

        // A hosts line names one host after its address. Later words are aliases upstream never read.
        if ((words.Length >= 2) && IPAddress.TryParse(words[0], out _) && TryName(words[1], out ListLine host))
            return host with { Kind = ListLineKind.Name };

        return ListLine.Nothing;
    }

    /// <summary>
    /// Makes the expression a pattern rule or a regex list line runs: over the lower-case name, in the mode that can't
    /// backtrack, so no pattern can stall a query.
    /// </summary>
    /// <returns>Null when the text isn't an expression that mode can run.</returns>
    public static Regex? TryCompile(string pattern)
    {
        try
        {
            return new Regex(pattern, RegexOptions.NonBacktracking | RegexOptions.CultureInvariant);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>The name after <c>||</c>, up to <c>^</c>. Only a rule for the whole domain counts.</summary>
    private static ListLine Adblock(ReadOnlySpan<char> rest, ListLineKind kind)
    {
        int end = rest.IndexOf('^');
        ReadOnlySpan<char> options = end < 0 ? [] : rest[(end + 1)..];
        if (end >= 0)
            rest = rest[..end];

        // Options narrow a rule to some kinds of request, which DNS can't tell apart. Only the two that mean the
        // whole site still leave a rule for the domain.
        bool wholeDomain = options.IsEmpty
            || ((options[0] == '$') && (options.Contains("doc", StringComparison.Ordinal)
                || options.Contains("all", StringComparison.Ordinal)));

        if (!wholeDomain || !TryName(rest.ToString(), out ListLine name))
            return ListLine.Nothing;

        return name with { Kind = kind };
    }

    private static bool TryName(string word, out ListLine name)
    {
        name = ListLine.Nothing;

        bool subdomainsOnly = word.StartsWith("*.", StringComparison.Ordinal);
        if (subdomainsOnly)
            word = word[2..];

        word = word.Trim('.');
        if ((word.Length == 0) || word.Contains('*'))
            return false;

        if (DnsClient.IsDomainNameUnicode(word))
        {
            try
            {
                word = DnsClient.ConvertDomainNameToAscii(word);
            }
            catch (ArgumentException)
            {
                return false;
            }
        }

        word = word.ToLowerInvariant();
        if (HostsFileNames.Contains(word) || IPAddress.TryParse(word, out _) || !DnsClient.IsDomainNameValid(word))
            return false;

        name = new ListLine(ListLineKind.Name, word, subdomainsOnly);
        return true;
    }

    private static bool IsPattern(string word) =>
        word.AsSpan().ContainsAny(PatternMarks) && (TryCompile(word) is not null);
}
