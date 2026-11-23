#nullable enable

using System;
using System.Net;
using System.Net.Sockets;
using DnsServerCore.Auth;
using DnsServerCore.Dns;
using DnsServerCore.Dns.ResourceRecords;
using DnsServerCore.Dns.ZoneManagers;
using DnsServerCore.Dns.Zones;
using TechnitiumLibrary.Net.Dns;
using TechnitiumLibrary.Net.Dns.ResourceRecords;

namespace DnsServerCore.Api;

/// <summary>
/// The PTR record an A or AAAA record's reverse option keeps for its address, in the zone that covers the address's
/// reverse name. When no zone covers it, a /24 or /64 primary zone is made. The old API and /api/v1 both use this,
/// each making its own permission checks first.
/// </summary>
internal static class ReversePtr
{
    /// <summary>The reverse name of an address: each octet or nibble under in-addr.arpa or ip6.arpa.</summary>
    public static string NameOf(IPAddress address) => Zone.GetReverseZone(address, IsIpv4(address) ? 32 : 128);

    /// <summary>
    /// The zone that covers an address's reverse name, or null when none does. A secondary copy of the root zone
    /// doesn't count, since it covers every name without holding records for them.
    /// </summary>
    public static AuthZoneInfo? FindZone(AuthZoneManager zones, IPAddress address)
    {
        AuthZoneInfo? zone = zones.FindAuthZoneInfo(NameOf(address));
        if ((zone is null) || ((zone.Name.Length == 0) && (zone.Type == AuthZoneType.Secondary)))
            return null;

        return zone;
    }

    /// <summary>Whether a reverse zone takes PTR changes: primary and forwarder zones do; others copy theirs.</summary>
    public static bool TakesChanges(AuthZoneInfo zone) => zone.Type is AuthZoneType.Primary or AuthZoneType.Forwarder;

    /// <summary>The name of the zone made for an address no zone covers: its /24 for IPv4, its /64 for IPv6.</summary>
    public static string NewZoneName(IPAddress address) => Zone.GetReverseZone(address, IsIpv4(address) ? 24 : 64);

    /// <summary>
    /// Makes the primary zone for an address no zone covers, granting it as any new zone, to its creator,
    /// Administrators, and DNS Administrators. Null when the engine refuses it. The caller saves the grants and the
    /// zone.
    /// </summary>
    public static AuthZoneInfo? CreateZone(
        DnsServer dnsServer,
        AuthManager authManager,
        User creator,
        IPAddress address
    )
    {
        AuthZoneInfo? zone = dnsServer.AuthZoneManager.CreatePrimaryZone(NewZoneName(address));
        if (zone is null)
            return null;

        authManager.GrantNewZone(zone.Name, creator);
        dnsServer.CacheZoneManager.DeleteZone(zone.Name);
        return zone;
    }

    /// <summary>
    /// Points the address's reverse name at <paramref name="target"/>, replacing any PTR records it had. The reverse
    /// zone is saved within seconds; a caller answering a request saves it first.
    /// </summary>
    public static void Set(
        AuthZoneManager zones,
        AuthZoneInfo reverseZone,
        IPAddress address,
        string target,
        uint ttl,
        uint expiryTtl
    )
    {
        DnsResourceRecord ptr = new(NameOf(address), DnsResourceRecordType.PTR, DnsClass.IN, ttl,
            new DnsPTRRecordData(target));
        GenericRecordInfo info = ptr.GetAuthGenericRecordInfo();
        info.LastModified = DateTime.UtcNow;
        info.ExpiryTtl = expiryTtl;

        zones.SetRecord(reverseZone.Name, ptr);
        zones.SaveZoneSoon(reverseZone.Name);
    }

    /// <summary>
    /// Deletes the address's PTR record that points at <paramref name="target"/>, leaving others. False when there
    /// was none. The reverse zone is saved within seconds; a caller answering a request saves it first.
    /// </summary>
    public static bool DeleteMatching(AuthZoneManager zones, AuthZoneInfo reverseZone, IPAddress address, string target)
    {
        string name = NameOf(address);
        foreach (DnsResourceRecord ptr in zones.GetRecords(reverseZone.Name, name, DnsResourceRecordType.PTR))
        {
            if ((ptr.RDATA is DnsPTRRecordData data) && data.Domain.Equals(target, StringComparison.OrdinalIgnoreCase))
            {
                zones.DeleteRecord(reverseZone.Name, name, DnsResourceRecordType.PTR, ptr.RDATA);
                zones.SaveZoneSoon(reverseZone.Name);
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Deletes every PTR record at the address's reverse name. The reverse zone is saved within seconds; a caller
    /// answering a request saves it first.
    /// </summary>
    public static void DeleteAll(AuthZoneManager zones, AuthZoneInfo reverseZone, IPAddress address)
    {
        zones.DeleteRecords(reverseZone.Name, NameOf(address), DnsResourceRecordType.PTR);
        zones.SaveZoneSoon(reverseZone.Name);
    }

    private static bool IsIpv4(IPAddress address) => address.AddressFamily == AddressFamily.InterNetwork;
}
