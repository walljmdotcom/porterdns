#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;

namespace DnsServerCore.Devices;

/// <summary>
/// Reads one IEEE registry file: RFC 4180 CSV, UTF-8, with the header
/// <c>Registry,Assignment,Organization Name,Organization Address</c>. Quoted fields may hold commas, doubled quotes,
/// and line breaks. Any row that can't be read rejects the whole file, so a damaged download never replaces a good
/// table; the one tolerance is a repeated assignment, where the first row wins, since the real MA-L file has two.
/// </summary>
internal static class VendorCsv
{
    private const int MaxFields = 8;

    private static readonly string[] Header =
        ["Registry", "Assignment", "Organization Name", "Organization Address"];

    /// <param name="names">Shares one string per organization across every file read with it.</param>
    /// <param name="rows">Organization names by assignment, the prefix's bits as a number.</param>
    /// <param name="error">Why the file was refused, naming the line.</param>
    public static bool TryParse(
        ReadOnlySpan<byte> utf8,
        VendorBlock block,
        NamePool names,
        out Dictionary<ulong, string> rows,
        [NotNullWhen(false)] out string? error
    )
    {
        rows = [];

        if (utf8.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF]))
            utf8 = utf8[3..];

        string text = Encoding.UTF8.GetString(utf8);
        ReadOnlySpan<char> leading = text.AsSpan().TrimStart();
        if (leading.IsEmpty)
        {
            error = "The file is empty.";
            return false;
        }

        if (leading[0] is '<' or '{' or '[')
        {
            error = "The file is an HTML or JSON page, not the registry.";
            return false;
        }

        Span<Field> fields = stackalloc Field[MaxFields];
        RecordReader reader = new(text);

        if (!reader.TryRead(fields, out int count, out bool lineBreak, out error))
            return false;

        if (!lineBreak || (count != Header.Length) || !IsHeader(text, fields))
        {
            error = "The first line isn't the registry's header.";
            return false;
        }

        string registry = VendorBlocks.RegistryName(block);
        int digits = VendorBlocks.PrefixBits(block) / 4;
        rows = new Dictionary<ulong, string>(text.Length / 80);

        while (!reader.AtEnd)
        {
            int line = reader.Line;
            if (!reader.TryRead(fields, out count, out lineBreak, out error))
                return false;

            if (!lineBreak)
            {
                error = "The file ends partway through line " + line + ".";
                return false;
            }

            if ((count == 1) && (fields[0].Length == 0))
                continue;

            if (count < 3)
            {
                error = "Line " + line + " has " + count + " field" + (count == 1 ? "" : "s")
                    + ", and a row needs at least three.";
                return false;
            }

            ReadOnlySpan<char> rowRegistry = Value(text, fields[0]);
            if (!rowRegistry.SequenceEqual(registry))
            {
                error = "Line " + line + " is in registry '" + rowRegistry.ToString() + "', not " + registry + ".";
                return false;
            }

            ReadOnlySpan<char> assignment = Value(text, fields[1]);
            if ((assignment.Length != digits) || !ulong.TryParse(
                    assignment,
                    NumberStyles.AllowHexSpecifier,
                    CultureInfo.InvariantCulture,
                    out ulong prefix
                ))
            {
                error = "Line " + line + "'s assignment '" + assignment.ToString() + "' isn't " + digits
                    + " hex digits.";
                return false;
            }

            string name = fields[2].Escaped
                ? names.Intern(Value(text, fields[2]).ToString().Replace("\"\"", "\"").AsSpan().Trim())
                : names.Intern(Value(text, fields[2]).Trim());

            if (name.Length == 0)
            {
                error = "Line " + line + " has no organization name.";
                return false;
            }

            rows.TryAdd(prefix, name);
        }

        error = null;
        return true;
    }

    private static bool IsHeader(string text, ReadOnlySpan<Field> fields)
    {
        for (int i = 0; i < Header.Length; i++)
        {
            if (!Value(text, fields[i]).SequenceEqual(Header[i]))
                return false;
        }

        return true;
    }

    private static ReadOnlySpan<char> Value(string text, Field field) => text.AsSpan(field.Start, field.Length);

    /// <summary>Where a field's text sits, inside its quotes if it has them.</summary>
    /// <param name="Escaped">The field holds doubled quotes that stand for one.</param>
    private readonly record struct Field(int Start, int Length, bool Escaped);

    private ref struct RecordReader
    {
        private readonly ReadOnlySpan<char> _text;
        private int _position;

        public RecordReader(string text)
        {
            _text = text;
            Line = 1;
        }

        public int Line { get; private set; }

        public readonly bool AtEnd => _position >= _text.Length;

        /// <summary>Reads one record, keeping the first <see cref="MaxFields"/> fields and counting the rest.</summary>
        /// <param name="lineBreak">Whether a line break ended the record, rather than the end of the text.</param>
        public bool TryRead(
            scoped Span<Field> fields,
            out int count,
            out bool lineBreak,
            [NotNullWhen(false)] out string? error
        )
        {
            count = 0;
            lineBreak = false;
            int recordLine = Line;

            while (true)
            {
                Field field;

                if ((_position < _text.Length) && (_text[_position] == '"'))
                {
                    int start = ++_position;
                    bool escaped = false;

                    while (true)
                    {
                        int quote = _text[_position..].IndexOf('"');
                        if (quote < 0)
                        {
                            error = "A quoted field on line " + recordLine + " never ends, so the file was cut short.";
                            return false;
                        }

                        Line += _text.Slice(_position, quote).Count('\n');
                        _position += quote;

                        if ((_position + 1 < _text.Length) && (_text[_position + 1] == '"'))
                        {
                            escaped = true;
                            _position += 2;
                            continue;
                        }

                        field = new Field(start, _position - start, escaped);
                        _position++;
                        break;
                    }
                }
                else
                {
                    int length = _text[_position..].IndexOfAny(',', '\r', '\n');
                    if (length < 0)
                        length = _text.Length - _position;

                    field = new Field(_position, length, false);
                    _position += length;
                }

                if (count < fields.Length)
                    fields[count] = field;

                count++;

                if (_position >= _text.Length)
                {
                    error = null;
                    return true;
                }

                switch (_text[_position])
                {
                    case ',':
                        _position++;
                        continue;

                    case '\r':
                        _position++;
                        if ((_position < _text.Length) && (_text[_position] == '\n'))
                            _position++;

                        break;

                    case '\n':
                        _position++;
                        break;

                    default:
                        error = "Line " + recordLine + " has text after a closing quote.";
                        return false;
                }

                Line++;
                lineBreak = true;
                error = null;
                return true;
            }
        }
    }
}

/// <summary>Hands out one string per distinct organization name, since many hold several blocks.</summary>
internal sealed class NamePool
{
    private readonly Dictionary<string, string> _names = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string>.AlternateLookup<ReadOnlySpan<char>> _lookup;

    public NamePool()
    {
        _lookup = _names.GetAlternateLookup<ReadOnlySpan<char>>();
    }

    public string Intern(ReadOnlySpan<char> name)
    {
        if (_lookup.TryGetValue(name, out string? existing))
            return existing;

        string added = name.ToString();
        _names.Add(added, added);
        return added;
    }
}
