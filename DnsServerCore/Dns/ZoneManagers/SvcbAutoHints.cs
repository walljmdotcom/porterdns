#nullable enable

using System;
using System.Collections.Generic;
using System.Net;
using DnsServerCore.Dns.ResourceRecords;
using TechnitiumLibrary.Net.Dns.ResourceRecords;

namespace DnsServerCore.Dns.ZoneManagers;

/// <summary>
/// Fills an SVCB or HTTPS record's ipv4hint and ipv6hint from the A and AAAA records its target name has in the
/// zone, for records set to keep their hints automatic.
/// </summary>
internal static class SvcbAutoHints
{
    /// <summary>
    /// The name whose addresses a record's hints list: its target, or its own name in service mode with the target
    /// ".". Null in alias mode with the target ".", which has no addresses.
    /// </summary>
    public static string? TargetNameOf(DnsResourceRecord svcbRecord)
    {
        DnsSVCBRecordData data = (DnsSVCBRecordData)svcbRecord.RDATA;

        if (data.TargetName.Length > 0)
            return data.TargetName;

        if (data.SvcPriority == 0)
            return null;

        return svcbRecord.Name;
    }

    /// <summary>Sets the hints in <paramref name="svcParams"/> for <paramref name="svcbRecord"/>'s target.</summary>
    /// <param name="importRecords">Records about to be imported, whose addresses count too.</param>
    public static void Resolve(
        AuthZoneManager zones,
        string zoneName,
        DnsResourceRecord svcbRecord,
        bool resolveIpv4Hint,
        bool resolveIpv6Hint,
        Dictionary<DnsSvcParamKey, DnsSvcParamValue> svcParams,
        IReadOnlyCollection<DnsResourceRecord>? importRecords = null
    )
    {
        if (TargetNameOf(svcbRecord) is string targetName)
            Resolve(zones, zoneName, targetName, resolveIpv4Hint, resolveIpv6Hint, svcParams, importRecords);
    }

    /// <summary>Sets the hints in <paramref name="svcParams"/> to <paramref name="targetName"/>'s addresses.</summary>
    /// <param name="importRecords">Records about to be imported, whose addresses count too.</param>
    public static void Resolve(
        AuthZoneManager zones,
        string zoneName,
        string targetName,
        bool resolveIpv4Hint,
        bool resolveIpv6Hint,
        Dictionary<DnsSvcParamKey, DnsSvcParamValue> svcParams,
        IReadOnlyCollection<DnsResourceRecord>? importRecords = null
    )
    {
        if (resolveIpv4Hint)
        {
            List<IPAddress> ipv4Hint =
                Addresses(zones, zoneName, targetName, DnsResourceRecordType.A, importRecords);

            if (ipv4Hint.Count > 0)
                svcParams[DnsSvcParamKey.IPv4Hint] = new DnsSvcIPv4HintParamValue(ipv4Hint);
            else
                svcParams.Remove(DnsSvcParamKey.IPv4Hint);
        }

        if (resolveIpv6Hint)
        {
            List<IPAddress> ipv6Hint =
                Addresses(zones, zoneName, targetName, DnsResourceRecordType.AAAA, importRecords);

            if (ipv6Hint.Count > 0)
                svcParams[DnsSvcParamKey.IPv6Hint] = new DnsSvcIPv6HintParamValue(ipv6Hint);
            else
                svcParams.Remove(DnsSvcParamKey.IPv6Hint);
        }
    }

    /// <summary>
    /// Updates the hints of every SVCB and HTTPS record in the zone that keeps them automatic and whose target is
    /// <paramref name="targetName"/>, after that name's A or AAAA records changed.
    /// </summary>
    public static void UpdateRecords(
        AuthZoneManager zones,
        string zoneName,
        string targetName,
        bool resolveIpv4Hint,
        bool resolveIpv6Hint
    )
    {
        List<DnsResourceRecord> svcbRecords = [];
        zones.ListAllZoneRecords(zoneName, [DnsResourceRecordType.SVCB, DnsResourceRecordType.HTTPS], svcbRecords);

        foreach (DnsResourceRecord record in svcbRecords)
        {
            SVCBRecordInfo info = record.GetAuthSVCBRecordInfo();
            if (!((info.AutoIpv4Hint && resolveIpv4Hint) || (info.AutoIpv6Hint && resolveIpv6Hint)))
                continue;

            if (!targetName.Equals(TargetNameOf(record), StringComparison.OrdinalIgnoreCase))
                continue;

            DnsSVCBRecordData oldData = (DnsSVCBRecordData)record.RDATA;
            Dictionary<DnsSvcParamKey, DnsSvcParamValue> svcParams = new(oldData.SvcParams);
            Resolve(zones, zoneName, targetName, resolveIpv4Hint, resolveIpv6Hint, svcParams);

            DnsSVCBRecordData newData = new(oldData.SvcPriority, oldData.TargetName, svcParams);
            DnsResourceRecord newRecord = new(record.Name, record.Type, record.Class, record.TTL, newData)
            {
                Tag = record.Tag,
            };

            zones.UpdateRecord(zoneName, record, newRecord);
        }
    }

    /// <summary>The enabled addresses the zone has for a name, then any new ones among the imported records.</summary>
    private static List<IPAddress> Addresses(
        AuthZoneManager zones,
        string zoneName,
        string targetName,
        DnsResourceRecordType type,
        IReadOnlyCollection<DnsResourceRecord>? importRecords
    )
    {
        List<IPAddress> addresses = [];

        foreach (DnsResourceRecord record in zones.GetRecords(zoneName, targetName, type))
        {
            if (!record.GetAuthGenericRecordInfo().Disabled)
                addresses.Add(AddressOf(record));
        }

        if (importRecords is null)
            return addresses;

        foreach (DnsResourceRecord record in importRecords)
        {
            if ((record.Type != type) || !record.Name.Equals(targetName, StringComparison.OrdinalIgnoreCase))
                continue;

            IPAddress address = AddressOf(record);
            if (!addresses.Contains(address))
                addresses.Add(address);
        }

        return addresses;
    }

    private static IPAddress AddressOf(DnsResourceRecord record) =>
        record.RDATA switch
        {
            DnsARecordData a => a.Address,
            DnsAAAARecordData aaaa => aaaa.Address,
            _ => throw new ArgumentException("Not an address record.", nameof(record)),
        };
}
