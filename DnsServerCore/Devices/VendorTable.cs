#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace DnsServerCore.Devices;

/// <summary>The registry row a MAC address falls in: who holds the block, which registry, and its size.</summary>
internal readonly record struct VendorMatch(string Name, VendorBlock Block, int PrefixBits);

/// <summary>The five registries' rows, matched by longest prefix. Immutable once built.</summary>
internal sealed class VendorTable
{
    private readonly Dictionary<ulong, string>[] _rows;

    private VendorTable(Dictionary<ulong, string>[] rows)
    {
        _rows = rows;

        int total = 0;
        foreach (Dictionary<ulong, string> block in rows)
            total += block.Count;

        Total = total;
        Version = ComputeVersion(rows);
    }

    /// <summary>A hash over the sorted rows, so an unchanged download has the version already held.</summary>
    public string Version { get; }

    public int Total { get; }

    public int Count(VendorBlock block) => _rows[(int)block].Count;

    /// <summary>The longest prefix any registry assigned that holds <paramref name="mac"/>.</summary>
    public VendorMatch? Find(MacAddress mac)
    {
        foreach (VendorBlock block in VendorBlocks.All)
        {
            int bits = VendorBlocks.PrefixBits(block);
            if (_rows[(int)block].TryGetValue(mac.Prefix(bits), out string? name))
                return new VendorMatch(name, block, bits);
        }

        return null;
    }

    /// <summary>
    /// Locally administered and in no registry. CID holders and a few pre-IEEE MA-L blocks also set the local bit,
    /// so the bit alone doesn't make an address random.
    /// </summary>
    /// <param name="match">What <see cref="Find"/> gave for the address.</param>
    public static bool IsRandomized(MacAddress mac, VendorMatch? match) => mac.IsLocallyAdministered && (match is null);

    /// <summary>Reads all five registry files and checks each holds its minimum row count.</summary>
    /// <param name="files">Each registry's file as downloaded, before any decoding.</param>
    /// <param name="error">Why the files were refused, naming the registry.</param>
    public static bool TryParse(
        IReadOnlyDictionary<VendorBlock, byte[]> files,
        [NotNullWhen(true)] out VendorTable? table,
        [NotNullWhen(false)] out string? error
    )
    {
        table = null;
        NamePool names = new();
        Dictionary<ulong, string>[] rows = new Dictionary<ulong, string>[VendorBlocks.All.Length];

        foreach (VendorBlock block in VendorBlocks.All)
        {
            string file = VendorBlocks.FileName(block);

            if (!files.TryGetValue(block, out byte[]? bytes))
            {
                error = file + " is missing.";
                return false;
            }

            if (!VendorCsv.TryParse(bytes, block, names, out Dictionary<ulong, string> blockRows, out string? reason))
            {
                error = file + ": " + reason;
                return false;
            }

            int minimum = VendorBlocks.MinimumRows(block);
            if (blockRows.Count < minimum)
            {
                error = file + " has " + blockRows.Count.ToString("N0", CultureInfo.InvariantCulture)
                    + " rows, fewer than the " + minimum.ToString("N0", CultureInfo.InvariantCulture)
                    + " the registry should hold.";
                return false;
            }

            rows[(int)block] = blockRows;
        }

        table = new VendorTable(rows);
        error = null;
        return true;
    }

    private static string ComputeVersion(Dictionary<ulong, string>[] rows)
    {
        using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = new byte[512];

        for (int block = 0; block < rows.Length; block++)
        {
            ulong[] prefixes = [.. rows[block].Keys];
            Array.Sort(prefixes);

            foreach (ulong prefix in prefixes)
            {
                string name = rows[block][prefix];
                int needed = 24 + Encoding.UTF8.GetMaxByteCount(name.Length);
                if (buffer.Length < needed)
                    buffer = new byte[needed];

                Span<byte> line = buffer;
                int length = 0;
                line[length++] = (byte)('0' + block);
                line[length++] = (byte)'\t';
                prefix.TryFormat(line[length..], out int written, "X", CultureInfo.InvariantCulture);
                length += written;
                line[length++] = (byte)'\t';
                length += Encoding.UTF8.GetBytes(name, line[length..]);
                line[length++] = (byte)'\n';

                hash.AppendData(line[..length]);
            }
        }

        return Convert.ToHexStringLower(hash.GetHashAndReset().AsSpan(0, 8));
    }
}
