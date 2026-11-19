#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace DnsServerCore.Api;

/// <summary>
/// One entry of the server log: a line that starts with the log's timestamp, and the lines after it that don't,
/// such as an exception's stack trace.
/// </summary>
/// <param name="Offset">The byte offset of the entry's first line in its file.</param>
/// <param name="At">When it was written, or null for lines at the top of a file that no timestamp line leads.</param>
/// <param name="Text">The entry with its timestamp taken off and its lines joined with <c>\n</c>.</param>
internal readonly record struct ServerLogEntry(long Offset, DateTime? At, string Text);

/// <summary>A page of entries in file order, and the offset the next, older page ends at.</summary>
internal sealed record ServerLogPage(IReadOnlyList<ServerLogEntry> Items, long? NextBefore);

/// <summary>
/// Reads a server log file backward from a byte offset, so a page needs no index and stays put while the file
/// grows: the log is only ever appended to.
/// </summary>
internal static class ServerLogReader
{
    /// <summary>How many bytes a filtered page reads before it stops short and hands back a cursor.</summary>
    public const long DefaultScanBudget = 8 * 1024 * 1024;

    private const int ChunkBytes = 64 * 1024;

    // "[2026-11-19 14:02:11 UTC] " or "[2026-11-19 14:02:11 Local] ".
    private const string StampFormat = "yyyy-MM-dd HH:mm:ss";
    private const int StampStart = 1;

    /// <summary>
    /// The up to <paramref name="limit"/> entries that end at or before <paramref name="before"/>, newest last,
    /// keeping only those whose text holds <paramref name="filter"/> when one is given.
    /// </summary>
    /// <param name="before">A byte offset; past the end of the file means the end.</param>
    /// <param name="scanBudget">
    /// The bytes of entries to go through before stopping at the next entry boundary. A filtered page that stops
    /// there may hold fewer than <paramref name="limit"/> entries and still have a next page.
    /// </param>
    public static async Task<ServerLogPage> ReadPageAsync(
        SafeFileHandle file,
        long before,
        int limit,
        string? filter,
        long scanBudget,
        CancellationToken cancellationToken
    )
    {
        ArgumentOutOfRangeException.ThrowIfNegative(before);
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);

        long end = Math.Min(before, RandomAccess.GetLength(file));
        PageBuilder page = new(end, limit, filter, scanBudget);

        // The bytes after the start of the chunk last read whose line starts in an earlier chunk.
        byte[] pending = [];
        long position = end;

        while ((position > 0) && !page.Done)
        {
            int length = (int)Math.Min(ChunkBytes, position);
            long chunkStart = position - length;
            byte[] buffer = new byte[length + pending.Length];

            int read = 0;
            while (read < length)
            {
                int got = await RandomAccess.ReadAsync(
                    file,
                    buffer.AsMemory(read, length - read),
                    chunkStart + read,
                    cancellationToken
                );

                if (got == 0)
                    throw new InvalidOperationException("The log file shrank while it was read.");

                read += got;
            }

            pending.CopyTo(buffer, length);
            position = chunkStart;

            int lineEnd = buffer.Length;
            for (int i = buffer.Length - 1; (i >= 0) && !page.Done; i--)
            {
                if (buffer[i] != (byte)'\n')
                    continue;

                page.AddLine(chunkStart + i + 1, Decode(buffer.AsSpan(i + 1, lineEnd - i - 1)));
                lineEnd = i;
            }

            pending = buffer[..lineEnd];
        }

        if ((position == 0) && !page.Done)
        {
            ReadOnlySpan<byte> firstLine = pending;
            if (firstLine.StartsWith(Encoding.UTF8.Preamble))
                firstLine = firstLine[Encoding.UTF8.Preamble.Length..];

            page.AddLine(0, Decode(firstLine));
            page.FinishFile();
        }

        return page.Build();
    }

    /// <summary>Encodes a byte offset as an opaque cursor.</summary>
    public static string EncodeCursor(long offset)
    {
        Span<byte> bytes = stackalloc byte[sizeof(long)];
        BitConverter.TryWriteBytes(bytes, offset);
        return Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    /// <summary>Reads a cursor <see cref="EncodeCursor"/> made.</summary>
    public static bool TryDecodeCursor(string cursor, out long offset)
    {
        offset = 0;
        if (cursor.Length != 11)
            return false;

        string base64 = cursor.Replace('-', '+').Replace('_', '/') + "=";
        Span<byte> bytes = stackalloc byte[sizeof(long)];
        if (!Convert.TryFromBase64String(base64, bytes, out int written) || (written != sizeof(long)))
            return false;

        offset = BitConverter.ToInt64(bytes);
        return offset >= 0;
    }

    /// <summary>Splits a line into its timestamp, in UTC, and the rest, when it starts with one.</summary>
    public static bool TryParseStamp(string line, out DateTime at, out string message)
    {
        at = default;
        message = line;

        if ((line.Length < StampStart + StampFormat.Length + 6) || (line[0] != '['))
            return false;

        ReadOnlySpan<char> stamp = line.AsSpan(StampStart, StampFormat.Length);
        ReadOnlySpan<char> zone = line.AsSpan(StampStart + StampFormat.Length);

        DateTimeKind kind;
        int skip;
        if (zone.StartsWith(" UTC] ", StringComparison.Ordinal))
        {
            kind = DateTimeKind.Utc;
            skip = 6;
        }
        else if (zone.StartsWith(" Local] ", StringComparison.Ordinal))
        {
            kind = DateTimeKind.Local;
            skip = 8;
        }
        else
        {
            return false;
        }

        if (!DateTime.TryParseExact(stamp, StampFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out at))
            return false;

        at = DateTime.SpecifyKind(at, kind).ToUniversalTime();
        message = line[(StampStart + StampFormat.Length + skip)..];
        return true;
    }

    private static string Decode(ReadOnlySpan<byte> line)
    {
        if (line.EndsWith((byte)'\r'))
            line = line[..^1];

        return Encoding.UTF8.GetString(line);
    }

    /// <summary>Gathers lines, newest first, into entries and the page they fill.</summary>
    private sealed class PageBuilder
    {
        private readonly long _end;
        private readonly int _limit;
        private readonly string? _filter;
        private readonly long _scanBudget;
        private readonly List<ServerLogEntry> _newestFirst = [];
        private readonly List<string> _continuation = [];

        private long _continuationOffset;
        private long? _lastEntryOffset;
        private bool _stoppedEarly;
        private bool _reachedStart;

        public PageBuilder(long end, int limit, string? filter, long scanBudget)
        {
            _end = end;
            _limit = limit;
            _filter = string.IsNullOrEmpty(filter) ? null : filter;
            _scanBudget = scanBudget;
        }

        public bool Done => _stoppedEarly || (_newestFirst.Count > _limit);

        /// <summary>Takes the next line back from the end. Blank lines are dropped.</summary>
        public void AddLine(long offset, string line)
        {
            if (line.Length == 0)
                return;

            if (!TryParseStamp(line, out DateTime at, out string message))
            {
                _continuation.Add(line);
                _continuationOffset = offset;
                return;
            }

            AddEntry(offset, at, message);
        }

        /// <summary>Ends lines at the top of the file that no timestamp line leads as an entry of their own.</summary>
        public void FinishFile()
        {
            if (_continuation.Count > 0)
                AddEntry(_continuationOffset, null, null);

            _reachedStart = true;
        }

        public ServerLogPage Build()
        {
            long? next = null;

            if (_newestFirst.Count > _limit)
            {
                _newestFirst.RemoveRange(_limit, _newestFirst.Count - _limit);
                next = _newestFirst[^1].Offset;
            }
            else if (!_reachedStart && (_lastEntryOffset is long last) && (last > 0))
            {
                next = last;
            }

            _newestFirst.Reverse();
            return new ServerLogPage(_newestFirst, next);
        }

        private void AddEntry(long offset, DateTime? at, string? message)
        {
            StringBuilder text = new(message ?? "");

            for (int i = _continuation.Count - 1; i >= 0; i--)
            {
                if ((message is not null) || (i < _continuation.Count - 1))
                    text.Append('\n');

                text.Append(_continuation[i]);
            }

            _continuation.Clear();
            _lastEntryOffset = offset;

            string entry = text.ToString();
            if ((_filter is null) || entry.Contains(_filter, StringComparison.OrdinalIgnoreCase))
                _newestFirst.Add(new ServerLogEntry(offset, at, entry));

            if (_end - offset >= _scanBudget)
                _stoppedEarly = true;
        }
    }
}
