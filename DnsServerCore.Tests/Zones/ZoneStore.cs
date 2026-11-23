using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using DnsServerCore.Data;
using DnsServerCore.Dns;
using DnsServerCore.Dns.Dnssec;
using DnsServerCore.Dns.ResourceRecords;
using DnsServerCore.Dns.ZoneManagers;
using DnsServerCore.Dns.Zones;
using TechnitiumLibrary.Net;
using TechnitiumLibrary.Net.Dns.ResourceRecords;
using Xunit;

namespace DnsServerCore.Tests.Zones;

/// <summary>A DNS server's zones opened over porter.db in a config folder, as the web service opens them.</summary>
internal static class ZoneStore
{
    /// <summary>Opens porter.db and loads the server's zones from it, importing zone files the first time.</summary>
    public static async Task OpenAsync(DnsServer server, string configFolder)
    {
        DataStore data = await DataStore.OpenAsync(configFolder, TestContext.Current.CancellationToken);
        await server.AuthZoneManager.OpenAsync(data.Porter, TestContext.Current.CancellationToken);
    }

    /// <summary>The names in porter.db's zones table, sorted.</summary>
    public static async Task<List<string>> NamesAsync(string configFolder) =>
        [
            .. (await Auth.AuthStore.RowsAsync(configFolder, "SELECT name FROM zones"))
                .Select(static row => (string)(row[0] ?? ""))
                .Order(StringComparer.Ordinal),
        ];

    /// <summary><see cref="Describe(AuthZoneManager, string)"/> for every zone the manager holds.</summary>
    public static List<string> Describe(AuthZoneManager zones) =>
        [.. zones.GetAllZones().SelectMany(zone => Describe(zones, zone.Name))];

    /// <summary>
    /// Everything a zone holds, one line each: its options, access lists, update policies, primary servers, history,
    /// DNSSEC keys with their private keys, and every record with its data in wire form and its metadata. Two zones
    /// compare equal exactly when they hold the same data. Records are sorted, since their order follows the zone's
    /// hash-ordered tables; times are to the millisecond, as porter.db keeps them; a missing comment reads as empty,
    /// as the zone file gives it.
    /// </summary>
    public static List<string> Describe(AuthZoneManager zones, string zoneName)
    {
        AuthZoneInfo zone = zones.GetAuthZoneInfo(zoneName, true)
            ?? throw new InvalidOperationException("No zone " + zoneName + ".");
        string z = "zone " + zone.Name + " ";
        AuthZoneType type = zone.Type;

        List<string> lines =
        [
            z + "type " + type + " disabled " + zone.Disabled + " modified " + Ms(zone.LastModified),
            z + "query " + zone.QueryAccess + " " + Acl(zone.QueryAccessNetworkACL),
        ];

        if (type != AuthZoneType.Stub)
        {
            IEnumerable<string> keyNames = zone.ZoneTransferTsigKeyNames ?? new HashSet<string>();
            lines.Add(z + "transfer " + zone.ZoneTransfer + " " + Acl(zone.ZoneTransferNetworkACL) + " keys "
                + string.Join(",", keyNames.Order(StringComparer.Ordinal)));
            lines.Add(z + "notify " + zone.Notify + " " + string.Join(",", zone.NotifyNameServers ?? []));
            lines.Add(z + "update " + zone.Update + " " + Acl(zone.UpdateNetworkACL));

            IReadOnlyList<DnsResourceRecord> history = zone.ZoneHistory ?? [];
            for (int i = 0; i < history.Count; i++)
            {
                DateTime? deletedOn = (history[i].Tag as HistoryRecordInfo)?.DeletedOn;
                lines.Add(z + "history " + i + " " + Record(history[i]) + " deleted "
                    + (deletedOn is DateTime at ? Ms(at) : "none"));
            }
        }

        if ((type is AuthZoneType.Primary or AuthZoneType.Forwarder) && (zone.UpdateSecurityPolicies is { } policies))
        {
            foreach ((string key, IReadOnlyDictionary<string, IReadOnlyList<DnsResourceRecordType>> names) in policies)
            {
                lines.Add(z + "policy " + key + " " + string.Join(
                    ";",
                    names.OrderBy(static n => n.Key, StringComparer.Ordinal)
                        .Select(static n => n.Key + "=" + string.Join(",", n.Value))
                ));
            }
        }

        if (type is AuthZoneType.Secondary or AuthZoneType.Stub)
        {
            lines.Add(z + "expiry " + Ms(zone.Expiry) + " primaries " + string.Join(
                ",",
                (zone.PrimaryNameServerAddresses ?? []).Select(static ns => ns.Protocol + ":" + ns.OriginalAddress)
            ));
        }

        if (type == AuthZoneType.Secondary)
        {
            lines.Add(z + "copy " + zone.PrimaryZoneTransferProtocol + " " + zone.PrimaryZoneTransferTsigKeyName + " "
                + zone.ValidateZone + " " + zone.ValidationFailed);
        }

        if (type == AuthZoneType.Primary)
        {
            foreach (DnssecPrivateKey key in (zone.DnssecPrivateKeys ?? []).OrderBy(static key => key.KeyTag))
            {
                lines.Add(z + "key " + string.Join(
                    " ",
                    key.KeyTag,
                    key.Algorithm,
                    key.KeyType,
                    key.State,
                    Ms(key.StateChangedOn),
                    Ms(key.StateTransitionBy),
                    key.IsRetiring,
                    key.RolloverDays,
                    Convert.ToHexString(key.ExportPrivateKey())
                ));
            }
        }

        List<DnsResourceRecord> records = [];
        zones.ListAllZoneRecords(zone.Name, records);
        List<string> recordLines = [];
        foreach (DnsResourceRecord record in records)
        {
            GenericRecordInfo info = record.GetAuthGenericRecordInfo();
            string extended = info switch
            {
                NSRecordInfo ns => " glue " + string.Join(",", (ns.GlueRecords ?? []).Select(Record)),
                SOARecordInfo soa => " dateSerial " + soa.UseSoaSerialDateScheme,
                SVCBRecordInfo svcb => " hints " + svcb.AutoIpv4Hint + "," + svcb.AutoIpv6Hint,
                _ => "",
            };

            recordLines.Add(z + "record " + Record(record) + " disabled " + info.Disabled + " comment '"
                + (info.Comments ?? "") + "' modified " + Ms(info.LastModified) + " expiry " + info.ExpiryTtl
                + extended);
        }

        lines.AddRange(recordLines.Order(StringComparer.Ordinal));
        return lines;
    }

    private static string Record(DnsResourceRecord record)
    {
        using MemoryStream rdata = new();
        record.RDATA.WriteTo(rdata);
        return record.Name + " " + record.Type + " " + record.Class + " " + record.TTL + " "
            + Convert.ToHexString(rdata.ToArray());
    }

    /// <summary>The list, with an empty one read as none, as the zone file reads it back.</summary>
    private static string Acl(IReadOnlyCollection<NetworkAccessControl>? acl) =>
        (acl is null) || (acl.Count == 0) ? "none" : string.Join(",", acl.Select(static entry => entry.ToString()));

    private static long Ms(DateTime time) => StoredTime.From(time).ToUnixTimeMilliseconds();
}
