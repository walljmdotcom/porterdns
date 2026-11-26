#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using DnsServerCore.Dns;
using DnsServerCore.Dns.ZoneManagers;
using DnsServerCore.Dns.Zones;
using TechnitiumLibrary.Net;

namespace DnsServerCore.Dhcp;

/// <summary>A zone the DHCP server writes a lease's record into.</summary>
/// <param name="Name">The zone's name.</param>
/// <param name="MustMake">Whether the server makes it, as a primary zone, before writing.</param>
internal readonly record struct LeaseZone(string Name, bool MustMake);

/// <summary>
/// Where the DHCP server writes the DNS records of a scope's leases. The server writes where this says, and the API
/// checks a caller's zone grants against the same answer before it saves a scope.
/// </summary>
/// <remarks>
/// A records go into the zone that covers the scope's domain, and the PTR record for each address into the zone that
/// covers the address's own reverse name. Where that zone is missing, or copies its records and isn't the zone the
/// server would make, the server makes one: the domain's zone, or for an address the reverse zone of its first
/// ceil(prefix / 8) octets, so a /20 scope makes one zone per /24 and a /25 one per address. A copying zone that is
/// exactly that name makes the server refuse, writing nothing.
/// </remarks>
internal static class LeaseZones
{
    private const string ReverseSuffix = ".in-addr.arpa";

    /// <summary>The zone the A records of a scope's leases go into, or null when the server refuses.</summary>
    public static LeaseZone? Forward(AuthZoneManager zones, string scopeDomain) =>
        Plan(zones.FindAuthZoneInfo(scopeDomain), scopeDomain);

    /// <summary>The zone the PTR record for an address of a scope goes into, or null when the server refuses.</summary>
    public static LeaseZone? Reverse(AuthZoneManager zones, IPAddress address, IPAddress subnetMask) =>
        Plan(ReversePtr.FindZone(zones, address), Zone.GetReverseZone(address, subnetMask));

    /// <summary>
    /// Every zone <see cref="Reverse"/> answers for some address in the range, without asking for each address. The
    /// range is walked in the blocks the server makes zones for, at most 256 of them within one subnet, plus every
    /// existing zone inside a block that holds an address of the range. A block whose addresses all fall in such
    /// deeper zones still counts the zone that covers the block, so this can name a zone no address would use, never
    /// miss one an address would. Each zone is named once, in the order the walk finds it.
    /// </summary>
    public static List<LeaseZone> ReverseForRange(
        AuthZoneManager zones,
        IPAddress first,
        IPAddress last,
        IPAddress subnetMask
    )
    {
        int width = subnetMask.GetSubnetMaskWidth();
        int blockBits = (width + 7) / 8 * 8;
        ulong blockSize = 1UL << (32 - blockBits);
        uint firstNumber = first.ConvertIpToNumber();
        uint lastNumber = last.ConvertIpToNumber();
        List<LeaseZone> planned = [];

        for (ulong start = firstNumber & ~(blockSize - 1); start <= lastNumber; start += blockSize)
        {
            string block = Zone.GetReverseZone(IPAddressExtensions.ConvertNumberToIp((uint)start), width);
            if ((Plan(zones.FindAuthZoneInfo(block), block) is LeaseZone zone) && !planned.Contains(zone))
                planned.Add(zone);
        }

        foreach (AuthZoneInfo deeper in zones.GetAllZones())
        {
            if (!TryParseBlock(deeper.Name, out uint blockStart, out int prefix) || (prefix <= blockBits))
                continue;

            ulong blockEnd = blockStart + (1UL << (32 - prefix)) - 1;
            if ((blockStart > lastNumber) || (firstNumber > blockEnd))
                continue;

            string block = Zone.GetReverseZone(IPAddressExtensions.ConvertNumberToIp(blockStart), width);
            if ((Plan(deeper, block) is LeaseZone zone) && !planned.Contains(zone))
                planned.Add(zone);
        }

        return planned;
    }

    /// <param name="covering">The zone that covers the name the record goes at, if any.</param>
    /// <param name="made">The zone the server makes when <paramref name="covering"/> can't take the record.</param>
    private static LeaseZone? Plan(AuthZoneInfo? covering, string made)
    {
        if ((covering is not null) && ReversePtr.TakesChanges(covering))
            return new LeaseZone(covering.Name, MustMake: false);

        if ((covering is null) || !covering.Name.Equals(made, StringComparison.OrdinalIgnoreCase))
            return new LeaseZone(made, MustMake: true);

        return null;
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
