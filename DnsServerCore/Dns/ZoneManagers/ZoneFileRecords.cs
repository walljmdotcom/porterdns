#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using DnsServerCore.Dns.ResourceRecords;
using TechnitiumLibrary.Net.Dns;
using TechnitiumLibrary.Net.Dns.ResourceRecords;

namespace DnsServerCore.Dns.ZoneManagers;

/// <summary>Why a record in a zone file can't be imported.</summary>
internal enum ZoneFileRecordProblem
{
    NotClassIn,
    OutsideZone,
}

/// <summary>A zone file parsed, but holds a record the zone can't take.</summary>
internal sealed class ZoneFileRecordException : DnsServerException
{
    public ZoneFileRecordException(ZoneFileRecordProblem problem, string recordName, string message)
        : base(message)
    {
        Problem = problem;
        RecordName = recordName;
    }

    public ZoneFileRecordProblem Problem { get; }

    public string RecordName { get; }
}

/// <summary>
/// Zone file text in and out of a zone. Each record's comment and disabled flag travel in the comment after its
/// line: the text itself, or a JSON object of <c>disabled</c> and <c>comments</c> when the record is disabled or
/// its comment starts with a brace. A writer puts one space after the semicolon and a reader drops it.
/// </summary>
internal static class ZoneFileRecords
{
    /// <summary>
    /// Reads the records of a zone file for <see cref="AuthZoneManager.ImportRecords"/>. Glue addresses outside the
    /// zone and DNSSEC records are left out, since the zone keeps its own signatures.
    /// </summary>
    /// <exception cref="ZoneFileRecordException">A record isn't class IN, or is outside the zone.</exception>
    /// <exception cref="FormatException">The text isn't a zone file; the message names the line.</exception>
    /// <exception cref="NotSupportedException">The file uses $INCLUDE.</exception>
    public static async Task<List<DnsResourceRecord>> ReadAsync(
        AuthZoneManager zones,
        string zoneName,
        TextReader zoneFile
    )
    {
        List<DnsResourceRecord> records = await ZoneFile.ReadZoneFileFromAsync(
            zoneFile,
            zoneName,
            zones.DefaultRecordTtl
        );
        List<DnsResourceRecord> imported = new(records.Count);
        DateTime utcNow = DateTime.UtcNow;

        foreach (DnsResourceRecord record in records)
        {
            if (record.Class != DnsClass.IN)
            {
                throw new ZoneFileRecordException(
                    ZoneFileRecordProblem.NotClassIn,
                    record.Name,
                    "Cannot import records: only IN class is supported by the DNS server."
                );
            }

            if (!AuthZoneManager.DomainBelongsToZone(zoneName, record.Name))
            {
                if (record.Type is DnsResourceRecordType.A or DnsResourceRecordType.AAAA)
                    continue; // glue

                throw new ZoneFileRecordException(
                    ZoneFileRecordProblem.OutsideZone,
                    record.Name,
                    "Cannot import records: the domain name '" + record.Name + "' does not belong to the zone '"
                    + zoneName + "'."
                );
            }

            if (record.Type is DnsResourceRecordType.DNSKEY or DnsResourceRecordType.RRSIG
                or DnsResourceRecordType.NSEC or DnsResourceRecordType.NSEC3 or DnsResourceRecordType.NSEC3PARAM)
            {
                continue;
            }

            if (record.Tag is string comment)
            {
                record.Tag = null;
                ApplyComment(record, comment, utcNow);
            }

            switch (record.Type)
            {
                case DnsResourceRecordType.NS:
                    record.SyncGlueRecords(records);
                    imported.Add(record);
                    break;

                case DnsResourceRecordType.SVCB:
                case DnsResourceRecordType.HTTPS:
                    imported.Add(WithAutoHints(zones, zoneName, record, records));
                    break;

                default:
                    imported.Add(record);
                    break;
            }
        }

        return imported;
    }

    /// <summary>Writes every record of a zone as zone file text.</summary>
    public static async Task WriteAsync(AuthZoneManager zones, string zoneName, TextWriter writer)
    {
        List<DnsResourceRecord> records = [];
        zones.ListAllZoneRecords(zoneName, records);

        foreach (DnsResourceRecord record in records)
        {
            if ((record.RDATA is DnsSVCBRecordData svcb) && (record.Tag is SVCBRecordInfo info))
            {
                if (info.AutoIpv4Hint)
                    svcb.AutoIpv4Hint = true;

                if (info.AutoIpv6Hint)
                    svcb.AutoIpv6Hint = true;
            }
        }

        await ZoneFile.WriteZoneFileToAsync(writer, zoneName, records, CommentOf);
    }

    /// <summary>
    /// The record info a zone file comment sets: the disabled flag and comments of a JSON comment, or the text
    /// itself with one leading space dropped, since the space after a semicolon is spacing and not comment.
    /// </summary>
    internal static (bool Disabled, string? Comments) ReadComment(string comment)
    {
        if (comment.TrimStart().StartsWith('{'))
        {
            try
            {
                using JsonDocument document = JsonDocument.Parse(comment);
                JsonElement json = document.RootElement;

                bool disabled = json.TryGetProperty("disabled", out JsonElement jsonDisabled)
                    && (jsonDisabled.ValueKind == JsonValueKind.True);

                string? comments = json.TryGetProperty("comments", out JsonElement jsonComments)
                    && (jsonComments.ValueKind == JsonValueKind.String)
                        ? jsonComments.GetString()
                        : null;

                return (disabled, comments);
            }
            catch (JsonException)
            {
                // Not JSON after all, so the brace is part of the text.
            }
        }

        string text = comment.StartsWith(' ') ? comment[1..] : comment;
        text = text.Replace("\\r", "").Replace("\\n", "\n");
        return (false, text.Length == 0 ? null : text);
    }

    /// <summary>The comment a record's line ends with, after the semicolon, or null for none.</summary>
    internal static string? CommentOf(DnsResourceRecord record)
    {
        if (record.Tag is null)
            return null;

        GenericRecordInfo info = record.GetAuthGenericRecordInfo();

        if (info.Disabled || ((info.Comments is not null) && info.Comments.TrimStart().StartsWith('{')))
        {
            using MemoryStream json = new();
            using (Utf8JsonWriter writer = new(json))
            {
                writer.WriteStartObject();
                writer.WriteBoolean("disabled", info.Disabled);
                writer.WriteString("comments", info.Comments);
                writer.WriteEndObject();
            }

            return " " + Encoding.UTF8.GetString(json.GetBuffer(), 0, (int)json.Length);
        }

        if (string.IsNullOrEmpty(info.Comments))
            return null;

        return " " + info.Comments.Replace("\r", "").Replace("\n", "\\n");
    }

    private static void ApplyComment(DnsResourceRecord record, string comment, DateTime utcNow)
    {
        (bool disabled, string? comments) = ReadComment(comment);

        // Makes the info type the record's type takes.
        GenericRecordInfo info = record.GetAuthGenericRecordInfo();

        info.LastModified = utcNow;
        info.Comments = comments;

        // An SOA can't be turned off.
        if (record.Type != DnsResourceRecordType.SOA)
            info.Disabled = disabled;
    }

    /// <summary>
    /// A record whose hints are set to stay automatic, with the hints filled from the zone's addresses and the
    /// imported ones.
    /// </summary>
    private static DnsResourceRecord WithAutoHints(
        AuthZoneManager zones,
        string zoneName,
        DnsResourceRecord record,
        IReadOnlyCollection<DnsResourceRecord> importRecords
    )
    {
        if ((record.RDATA is not DnsSVCBRecordData data) || !(data.AutoIpv4Hint || data.AutoIpv6Hint))
            return record;

        SVCBRecordInfo info = record.GetAuthSVCBRecordInfo();
        if (data.AutoIpv4Hint)
            info.AutoIpv4Hint = true;

        if (data.AutoIpv6Hint)
            info.AutoIpv6Hint = true;

        Dictionary<DnsSvcParamKey, DnsSvcParamValue> svcParams = new(data.SvcParams);
        SvcbAutoHints.Resolve(zones, zoneName, record, data.AutoIpv4Hint, data.AutoIpv6Hint, svcParams, importRecords);

        DnsSVCBRecordData hinted = new(data.SvcPriority, data.TargetName, svcParams);
        return new DnsResourceRecord(record.Name, record.Type, record.Class, record.TTL, hinted) { Tag = record.Tag };
    }
}
