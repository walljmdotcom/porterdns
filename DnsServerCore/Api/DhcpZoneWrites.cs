#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using DnsServerCore.Dns.ZoneManagers;
using DnsServerCore.Dns.Zones;
using TechnitiumLibrary.Net;

namespace DnsServerCore.Api;

/// <summary>
/// The zones a scope that adds lease names to DNS would have the DHCP engine write, worked out the way the engine
/// picks them, so the API can check the caller's grants before saving the scope. Each entry is a zone the engine
/// would write records into, or null for a zone it would make.
/// </summary>
/// <remarks>
/// The engine writes A records into the zone that covers the scope's domain, and the PTR record for each address
/// into the zone that covers the address's own reverse name. Where that zone is missing, or copies its records and
/// isn't the zone the engine would make, it makes one: the domain's zone, or for an address the reverse zone of its
/// first ceil(prefix / 8) octets, so a /20 scope makes one zone per /24 and a /25 one per address. A copying zone
/// that is exactly that name makes the engine refuse, writing nothing.
/// </remarks>
internal static class DhcpZoneWrites
{
    private const string ReverseSuffix = ".in-addr.arpa";

    public static List<AuthZoneInfo?> Forward(AuthZoneManager zones, string domain)
    {
        List<AuthZoneInfo?> writes = [];
        Add(writes, zones.FindAuthZoneInfo(domain), domain);
        return writes;
    }

    /// <summary>
    /// The zones the PTR records of every address in the range would go to. The range is walked in the blocks the
    /// engine makes zones for, at most 256 of them within one subnet, plus every existing zone inside a block that
    /// holds an address of the range. A block whose addresses all fall in such deeper zones still counts the zone
    /// that covers the block, so this can ask for a grant the engine wouldn't use, never miss one it would.
    /// </summary>
    public static List<AuthZoneInfo?> Reverse(
        AuthZoneManager zones,
        IPAddress first,
        IPAddress last,
        IPAddress mask
    )
    {
        int width = mask.GetSubnetMaskWidth();
        int blockBits = (width + 7) / 8 * 8;
        ulong blockSize = 1UL << (32 - blockBits);
        uint firstNumber = first.ConvertIpToNumber();
        uint lastNumber = last.ConvertIpToNumber();
        List<AuthZoneInfo?> writes = [];

        for (ulong start = firstNumber & ~(blockSize - 1); start <= lastNumber; start += blockSize)
        {
            string block = Zone.GetReverseZone(IPAddressExtensions.ConvertNumberToIp((uint)start), width);
            Add(writes, zones.FindAuthZoneInfo(block), block);
        }

        foreach (AuthZoneInfo zone in zones.GetAllZones())
        {
            if (!TryParseBlock(zone.Name, out uint blockStart, out int prefix) || (prefix <= blockBits))
                continue;

            ulong blockEnd = blockStart + (1UL << (32 - prefix)) - 1;
            if ((blockStart <= lastNumber) && (firstNumber <= blockEnd))
                Add(writes, zone, Zone.GetReverseZone(IPAddressExtensions.ConvertNumberToIp(blockStart), width));
        }

        return writes;
    }

    /// <param name="made">The zone the engine makes when <paramref name="covering"/> can't take the records.</param>
    private static void Add(List<AuthZoneInfo?> writes, AuthZoneInfo? covering, string made)
    {
        if ((covering is not null) && (covering.Type is AuthZoneType.Primary or AuthZoneType.Forwarder))
        {
            if (!writes.Any(zone => (zone is not null) && zone.Name.Equals(covering.Name, StringComparison.Ordinal)))
                writes.Add(covering);
        }
        else if ((covering is null) || !covering.Name.Equals(made, StringComparison.OrdinalIgnoreCase))
        {
            if (!writes.Contains(null))
                writes.Add(null);
        }
    }

    /// <summary>The IPv4 block an in-addr.arpa zone name such as 1.168.192.in-addr.arpa covers.</summary>
    private static bool TryParseBlock(string name, out uint start, out int prefix)
    {
        start = 0;
        prefix = 0;
        if (!name.EndsWith(ReverseSuffix, StringComparison.OrdinalIgnoreCase))
            return false;

        string[] labels = name[..^ReverseSuffix.Length].Split('.');
        if (labels.Length > 4)
            return false;

        for (int i = 0; i < labels.Length; i++)
        {
            string label = labels[labels.Length - 1 - i];
            if (!byte.TryParse(label, NumberStyles.None, CultureInfo.InvariantCulture, out byte octet))
                return false;

            start |= (uint)octet << (24 - (8 * i));
        }

        prefix = 8 * labels.Length;
        return true;
    }
}
