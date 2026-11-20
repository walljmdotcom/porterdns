#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace DnsServerCore.Devices;

/// <summary>One resolved neighbor: an IPv4 address and the MAC answering for it.</summary>
internal readonly record struct ArpEntry(IPAddress Address, MacAddress Mac);

/// <summary>Where the device registry reads the host's ARP table from.</summary>
internal interface IArpSource
{
    Task<IReadOnlyList<ArpEntry>> ReadAsync(CancellationToken cancellationToken);
}

/// <summary>The Linux kernel's ARP table, from /proc/net/arp. Other systems have none, and read as empty.</summary>
internal sealed class ProcNetArpSource : IArpSource
{
    private const string Path = "/proc/net/arp";

    // ATF_COM: the entry holds a resolved hardware address.
    private const int CompleteFlag = 0x2;

    public async Task<IReadOnlyList<ArpEntry>> ReadAsync(CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsLinux() || !File.Exists(Path))
            return [];

        return Parse(await File.ReadAllTextAsync(Path, cancellationToken));
    }

    /// <summary>
    /// Reads the table's text: a header line, then one line per entry of whitespace-separated columns, IP address,
    /// HW type, flags (hex), HW address, mask, and device. Incomplete entries, lines that don't parse, and group or
    /// all-zero MACs are left out.
    /// </summary>
    public static IReadOnlyList<ArpEntry> Parse(string text)
    {
        List<ArpEntry> entries = [];
        bool header = true;
        Span<Range> columns = stackalloc Range[7];

        foreach (ReadOnlySpan<char> line in text.AsSpan().EnumerateLines())
        {
            if (header)
            {
                header = false;
                continue;
            }

            ReadOnlySpan<char> trimmed = line.Trim();
            int count = trimmed.SplitAny(columns, " \t", StringSplitOptions.RemoveEmptyEntries);
            if (count < 4)
                continue;

            if (!IPAddress.TryParse(trimmed[columns[0]], out IPAddress? address)
                || (address.AddressFamily != AddressFamily.InterNetwork))
            {
                continue;
            }

            ReadOnlySpan<char> flagsText = trimmed[columns[2]];
            if (flagsText.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
                flagsText = flagsText[2..];

            if (!int.TryParse(flagsText, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out int flags)
                || ((flags & CompleteFlag) == 0))
            {
                continue;
            }

            if (!MacAddress.TryParse(trimmed[columns[3]], out MacAddress mac) || (mac.Value == 0) || mac.IsGroup)
                continue;

            entries.Add(new ArpEntry(address, mac));
        }

        return entries;
    }
}
