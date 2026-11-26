#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;

namespace DnsServerCore.Blocking;

/// <summary>The form most of a list's lines take.</summary>
internal enum BlockListFormat
{
    /// <summary>One domain per line.</summary>
    Domains,

    /// <summary>Hosts file lines: an address, then a name.</summary>
    Hosts,

    /// <summary>Adblock lines: <c>||name^</c>.</summary>
    Adblock,

    /// <summary>One regular expression per line.</summary>
    Regex,
}

/// <summary>
/// A downloaded list, read: the names and patterns it lists, and the names an Adblock list says to leave alone. Whether
/// the list blocks or allows what it names is its owner's to say.
/// </summary>
internal sealed class ParsedBlockList
{
    private static readonly Regex TitleLine = new(
        @"^[!#]\s*Title:\s*(?<title>\S.*)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking
    );

    private readonly List<(string Text, Regex Expression)> _patterns = [];

    private ParsedBlockList()
    {
    }

    public DomainSet Names { get; } = new();

    /// <summary>Names an Adblock list excepts from blocking (<c>@@||name^</c>).</summary>
    public DomainSet Exceptions { get; } = new();

    public IReadOnlyList<(string Text, Regex Expression)> Patterns => _patterns;

    /// <summary>The names and patterns the list holds, exceptions left out.</summary>
    public int EntryCount => Names.Count + _patterns.Count;

    public BlockListFormat Format { get; private set; }

    /// <summary>The name the list gives itself in a <c>Title:</c> comment, or null.</summary>
    public string? Title { get; private set; }

    /// <summary>
    /// Reads a list a line at a time. Each line is taken for what it is, so a list may mix forms, and a line that is
    /// none of them is passed over.
    /// </summary>
    public static ParsedBlockList Parse(TextReader reader)
    {
        ParsedBlockList list = new();
        int hosts = 0;
        int adblock = 0;
        int plain = 0;

        while (reader.ReadLine() is string line)
        {
            if ((list.Title is null) && (line.Length > 0) && (line[0] is '!' or '#'))
            {
                Match title = TitleLine.Match(line.Trim());
                if (title.Success)
                    list.Title = title.Groups["title"].Value.Trim();
            }

            // In a list, as upstream read it, "*.name" lists the name itself along with what's under it. Only a
            // person's rule keeps the star's narrower meaning.
            ListLine entry = BlockingNames.ParseLine(line) with { SubdomainsOnly = false };
            switch (entry.Kind)
            {
                case ListLineKind.Name:
                    if (list.Names.Add(entry))
                    {
                        ReadOnlySpan<char> start = line.AsSpan().TrimStart();
                        if (start.StartsWith("||", StringComparison.Ordinal))
                            adblock++;
                        else if (start.IndexOfAny(' ', '\t') >= 0)
                            hosts++;
                        else
                            plain++;
                    }

                    break;

                case ListLineKind.Exception:
                    list.Exceptions.Add(entry);
                    adblock++;
                    break;

                case ListLineKind.Pattern:
                    if (BlockingNames.TryCompile(entry.Value) is Regex expression)
                        list._patterns.Add((entry.Value, expression));

                    break;
            }
        }

        list.Names.TrimExcess();
        list.Exceptions.TrimExcess();

        int patterns = list._patterns.Count;
        list.Format =
            (patterns > Math.Max(Math.Max(hosts, adblock), plain)) ? BlockListFormat.Regex
            : (adblock >= Math.Max(hosts, plain)) && (adblock > 0) ? BlockListFormat.Adblock
            : (hosts >= plain) && (hosts > 0) ? BlockListFormat.Hosts
            : BlockListFormat.Domains;

        return list;
    }

    /// <summary>Whether the list names this name, and by which line.</summary>
    /// <param name="name">The name asked for, in lower case with no trailing dot.</param>
    public bool TryMatch(ReadOnlySpan<char> name, out string? rule)
    {
        if (Names.TryMatch(name, out rule))
            return true;

        foreach ((string text, Regex expression) in _patterns)
        {
            if (expression.IsMatch(name))
            {
                rule = text;
                return true;
            }
        }

        rule = null;
        return false;
    }
}
