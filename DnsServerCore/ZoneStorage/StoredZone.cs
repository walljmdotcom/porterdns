#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using DnsServerCore.Data;
using DnsServerCore.Dns.Dnssec;
using DnsServerCore.Dns.ResourceRecords;
using DnsServerCore.Dns.Zones;
using DnsServerCore.Settings;
using Microsoft.Data.Sqlite;
using TechnitiumLibrary.IO;
using TechnitiumLibrary.Net;
using TechnitiumLibrary.Net.Dns;
using TechnitiumLibrary.Net.Dns.ResourceRecords;

namespace DnsServerCore.ZoneStorage;

/// <summary>One zone as porter.db holds it: its row and the rows of everything it keeps.</summary>
/// <remarks>The rows' zone ids are the stored zone's when read, and 0 when captured from memory.</remarks>
internal sealed record StoredZone(
    ZoneRow Zone,
    List<ZoneAccessRow> Access,
    List<ZoneTsigKeyRow> TransferTsigKeys,
    List<ZoneAddressRow> NotifyNameServers,
    List<ZoneUpdatePolicyRow> UpdatePolicies,
    List<ZoneNameServerRow> PrimaryNameServers,
    List<ZoneDnssecKeyRow> DnssecKeys,
    List<ZoneRecordRow> Records,
    List<ZoneGlueRow> Glue,
    List<ZoneHistoryRow> History
)
{
    private const string QueryList = "query";
    private const string TransferList = "transfer";
    private const string UpdateList = "update";

    /// <summary>Reads every zone as of one commit.</summary>
    /// <returns>
    /// The zones, or null when porter.db doesn't hold them yet and upstream's files are still to import.
    /// </returns>
    public static async Task<List<StoredZone>?> ReadAllAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken
    )
    {
        await using SqliteTransaction transaction = connection.BeginTransaction(deferred: true);
        SqliteConnection c = connection;
        CancellationToken ct = cancellationToken;

        List<DateTimeOffset> imported = await ZoneCommands.SelectZoneImportAsync(c, ct).ToListAsync(ct);
        List<ZoneRow> zones = await ZoneCommands.SelectZonesAsync(c, ct).ToListAsync(ct);
        if (imported.Count == 0)
        {
            if (zones.Count > 0)
                throw Damaged("it holds zones but no record of their import");

            return null;
        }

        Dictionary<long, List<ZoneAccessRow>> access =
            await ByZoneAsync(ZoneCommands.SelectZoneAccessAsync(c, ct), static row => row.ZoneId, ct);
        Dictionary<long, List<ZoneTsigKeyRow>> tsigKeys =
            await ByZoneAsync(ZoneCommands.SelectZoneTransferTsigKeysAsync(c, ct), static row => row.ZoneId, ct);
        Dictionary<long, List<ZoneAddressRow>> notify =
            await ByZoneAsync(ZoneCommands.SelectZoneNotifyNameServersAsync(c, ct), static row => row.ZoneId, ct);
        Dictionary<long, List<ZoneUpdatePolicyRow>> policies =
            await ByZoneAsync(ZoneCommands.SelectZoneUpdatePoliciesAsync(c, ct), static row => row.ZoneId, ct);
        Dictionary<long, List<ZoneNameServerRow>> primaries =
            await ByZoneAsync(ZoneCommands.SelectZonePrimaryNameServersAsync(c, ct), static row => row.ZoneId, ct);
        Dictionary<long, List<ZoneDnssecKeyRow>> keys =
            await ByZoneAsync(ZoneCommands.SelectZoneDnssecKeysAsync(c, ct), static row => row.ZoneId, ct);
        Dictionary<long, List<ZoneRecordRow>> records =
            await ByZoneAsync(ZoneCommands.SelectZoneRecordsAsync(c, ct), static row => row.ZoneId, ct);
        Dictionary<long, List<ZoneGlueRow>> glue =
            await ByZoneAsync(ZoneCommands.SelectZoneRecordGlueAsync(c, ct), static row => row.ZoneId, ct);
        Dictionary<long, List<ZoneHistoryRow>> history =
            await ByZoneAsync(ZoneCommands.SelectZoneHistoryAsync(c, ct), static row => row.ZoneId, ct);

        return
        [
            .. zones.Select(zone => new StoredZone(
                zone,
                Of(access, zone.Id),
                Of(tsigKeys, zone.Id),
                Of(notify, zone.Id),
                Of(policies, zone.Id),
                Of(primaries, zone.Id),
                Of(keys, zone.Id),
                Of(records, zone.Id),
                Of(glue, zone.Id),
                Of(history, zone.Id)
            )),
        ];
    }

    /// <summary>
    /// Replaces each named zone's rows with its zone in <paramref name="zones"/>, in one transaction that waits for
    /// the disk. A name with no zone there is deleted.
    /// </summary>
    public static async Task WriteAsync(
        SqliteConnection connection,
        IReadOnlyCollection<string> names,
        IReadOnlyList<StoredZone> zones,
        CancellationToken cancellationToken
    )
    {
        await DataStore.UseFullSyncAsync(connection, cancellationToken);
        await using SqliteTransaction transaction = connection.BeginTransaction();

        foreach (string name in names)
            await ZoneCommands.DeleteZoneAsync(connection, name, cancellationToken).ExecuteAsync(cancellationToken);

        foreach (StoredZone zone in zones)
            await zone.InsertAsync(connection, cancellationToken);

        await transaction.CommitAsync(cancellationToken);
    }

    /// <summary>
    /// Replaces every zone with <paramref name="zones"/>, in one transaction that waits for the disk, and records that
    /// the zones live in porter.db when it doesn't say so yet.
    /// </summary>
    public static async Task WriteAllAsync(
        SqliteConnection connection,
        IReadOnlyList<StoredZone> zones,
        bool imported,
        CancellationToken cancellationToken
    )
    {
        await DataStore.UseFullSyncAsync(connection, cancellationToken);
        await using SqliteTransaction transaction = connection.BeginTransaction();

        await ZoneCommands.DeleteZonesAsync(connection, cancellationToken).ExecuteAsync(cancellationToken);
        foreach (StoredZone zone in zones)
            await zone.InsertAsync(connection, cancellationToken);

        if (imported)
        {
            await ZoneCommands.InsertZoneImportAsync(connection, DateTimeOffset.UtcNow, cancellationToken)
                .ExecuteAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
    }

    /// <summary>The zone as it stands in memory, in porter.db's rows, holding what the zone file held.</summary>
    /// <param name="zone">The zone, read with its history.</param>
    /// <param name="records">Every record of the zone.</param>
    public static StoredZone Capture(AuthZoneInfo zone, IReadOnlyList<DnsResourceRecord> records)
    {
        AuthZoneType type = zone.Type;
        bool stub = type == AuthZoneType.Stub;
        bool secondary = type == AuthZoneType.Secondary;
        bool copies = secondary || stub;

        ZoneRow row = new(
            0,
            zone.Name,
            (long)type,
            zone.Disabled,
            StoredTime.From(zone.LastModified),
            (long)zone.QueryAccess,
            stub ? null : (long)zone.ZoneTransfer,
            stub ? null : (long)zone.Notify,
            stub ? null : (long)zone.Update,
            copies ? StoredTime.From(zone.Expiry) : null,
            secondary ? (long)zone.PrimaryZoneTransferProtocol : null,
            secondary && !string.IsNullOrEmpty(zone.PrimaryZoneTransferTsigKeyName)
                ? zone.PrimaryZoneTransferTsigKeyName
                : null,
            secondary ? zone.ValidateZone : null,
            secondary ? zone.ValidationFailed : null
        );

        List<ZoneAccessRow> access = [.. AccessRows(QueryList, zone.QueryAccessNetworkACL)];
        List<ZoneTsigKeyRow> tsigKeys = [];
        List<ZoneAddressRow> notify = [];
        List<ZoneHistoryRow> history = [];
        if (!stub)
        {
            access.AddRange(AccessRows(TransferList, zone.ZoneTransferNetworkACL));
            access.AddRange(AccessRows(UpdateList, zone.UpdateNetworkACL));
            tsigKeys.AddRange(
                (zone.ZoneTransferTsigKeyNames ?? new HashSet<string>())
                    .Distinct(StringComparer.Ordinal)
                    .Select(static name => new ZoneTsigKeyRow(0, name))
            );
            notify.AddRange(
                (zone.NotifyNameServers ?? []).Select(static (address, i) => new ZoneAddressRow(0, i, address))
            );
            history.AddRange((zone.ZoneHistory ?? []).Select(HistoryRow));
        }

        List<ZoneUpdatePolicyRow> policies = type is AuthZoneType.Primary or AuthZoneType.Forwarder
            ? PolicyRows(zone.UpdateSecurityPolicies)
            : [];

        List<ZoneNameServerRow> primaries = copies
            ? [
                .. (zone.PrimaryNameServerAddresses ?? []).Select(
                    static (server, i) => new ZoneNameServerRow(0, i, (long)server.Protocol, server.OriginalAddress)
                ),
            ]
            : [];

        List<ZoneDnssecKeyRow> keys = type == AuthZoneType.Primary
            ? [.. (zone.DnssecPrivateKeys ?? []).Select(KeyRow)]
            : [];

        List<ZoneRecordRow> recordRows = new(records.Count);
        List<ZoneGlueRow> glue = [];
        for (int i = 0; i < records.Count; i++)
        {
            DnsResourceRecord record = records[i];
            GenericRecordInfo info = record.GetAuthGenericRecordInfo();
            recordRows.Add(new ZoneRecordRow(
                0,
                i,
                record.Name,
                (long)record.Type,
                (long)record.Class,
                record.TTL,
                Rdata(record.RDATA),
                info.Disabled,
                string.IsNullOrEmpty(info.Comments) ? null : info.Comments,
                StoredTime.From(info.LastModified),
                info.ExpiryTtl,
                (info as SOARecordInfo)?.UseSoaSerialDateScheme,
                (info as SVCBRecordInfo)?.AutoIpv4Hint,
                (info as SVCBRecordInfo)?.AutoIpv6Hint
            ));

            if (info is NSRecordInfo { GlueRecords: IReadOnlyList<DnsResourceRecord> glueRecords })
            {
                glue.AddRange(glueRecords.Select((glueRecord, j) => new ZoneGlueRow(
                    0,
                    i,
                    j,
                    glueRecord.Name,
                    (long)glueRecord.Type,
                    (long)glueRecord.Class,
                    glueRecord.TTL,
                    Rdata(glueRecord.RDATA)
                )));
            }
        }

        return new StoredZone(row, access, tsigKeys, notify, policies, primaries, keys, recordRows, glue, history);
    }

    /// <summary>
    /// The zone's options and records, ready to load, as reading its zone file gives them: an empty list is null or
    /// empty where the zone file's reader gives that, and a comment is never null.
    /// </summary>
    /// <exception cref="InvalidDataException">A value is one the server can't take.</exception>
    public (AuthZoneInfo Info, DnsResourceRecord[] Records) ToZone()
    {
        try
        {
            return BuildZone();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Record data and keys go through the zone file's readers, which throw what malformed input makes them.
            throw Damaged("zone '" + (Zone.Name.Length == 0 ? "<root>" : Zone.Name) + "': " + ex.Message.TrimEnd('.'));
        }
    }

    public static InvalidDataException Damaged(string what) =>
        new("porter.db's zones are damaged: " + what + ". The server won't start on them; restore porter.db.");

    private (AuthZoneInfo Info, DnsResourceRecord[] Records) BuildZone()
    {
        ZoneRow row = Zone;
        AuthZoneType type = StoredSettings.Enum<AuthZoneType>(row.Type, "zone type");
        if (type == AuthZoneType.Unknown)
            throw new InvalidDataException("its zone type 0 isn't one the server loads");

        bool stub = type == AuthZoneType.Stub;
        bool secondary = type == AuthZoneType.Secondary;
        bool copies = secondary || stub;

        AuthZoneTransfer transfer = default;
        AuthZoneNotify notify = default;
        AuthZoneUpdate update = default;
        HashSet<string>? tsigKeyNames = null;
        DnsResourceRecord[]? history = null;
        IPAddress[]? notifyNameServers = null;
        if (!stub)
        {
            transfer = RequiredEnum<AuthZoneTransfer>(row.ZoneTransfer, "zone transfer");
            notify = RequiredEnum<AuthZoneNotify>(row.Notify, "notify");
            update = RequiredEnum<AuthZoneUpdate>(row.DynamicUpdate, "dynamic update");
            tsigKeyNames = [.. TransferTsigKeys.Select(static key => key.Name)];
            history = [.. History.Select(ToHistoryRecord)];
            notifyNameServers = NotifyNameServers.Count == 0
                ? null
                : [.. NotifyNameServers.Select(static server => server.Address)];
        }

        IReadOnlyDictionary<string, IReadOnlyDictionary<string, IReadOnlyList<DnsResourceRecordType>>>? policies =
            type is AuthZoneType.Primary or AuthZoneType.Forwarder ? Policies() : null;

        DnssecPrivateKey[]? keys = (type == AuthZoneType.Primary) && (DnssecKeys.Count > 0)
            ? [.. DnssecKeys.Select(ToKey)]
            : null;

        NameServerAddress[]? primaries = copies && (PrimaryNameServers.Count > 0)
            ? [.. PrimaryNameServers.Select(ToNameServer)]
            : null;

        DnsTransportProtocol protocol = secondary
            ? RequiredEnum<DnsTransportProtocol>(row.PrimaryTransferProtocol, "primary transfer protocol")
            : default;

        DateTime expiry = copies
            ? (row.ExpiryAt ?? throw new InvalidDataException("it has no expiry")).UtcDateTime
            : default;

        AuthZoneInfo info = new(
            row.Name,
            type,
            row.LastModifiedAt.UtcDateTime,
            row.Disabled,
            StoredSettings.Enum<AuthZoneQueryAccess>(row.QueryAccess, "query access"),
            AccessList(QueryList),
            transfer,
            AccessList(TransferList),
            tsigKeyNames,
            history,
            notify,
            notifyNameServers,
            update,
            AccessList(UpdateList),
            policies,
            keys,
            primaries,
            protocol,
            secondary ? row.PrimaryTransferTsigKeyName : null,
            expiry,
            secondary && Required(row.ValidateZone, "validate zone"),
            secondary && Required(row.ValidationFailed, "validation failed")
        );

        DnsResourceRecord[] records = ToRecords();

        // A forwarder zone without one gets a placeholder at load; every other zone answers from its own.
        bool hasSoa = records.Any(
            record => (record.Type == DnsResourceRecordType.SOA)
                && record.Name.Equals(row.Name, StringComparison.OrdinalIgnoreCase)
        );
        if ((type != AuthZoneType.Forwarder) && !hasSoa)
            throw new InvalidDataException("it has no SOA record");

        return (info, records);
    }

    private DnsResourceRecord[] ToRecords()
    {
        Dictionary<long, List<ZoneGlueRow>> glue = GroupedBy(Glue, static row => row.RecordPosition);
        DnsResourceRecord[] records = new DnsResourceRecord[Records.Count];

        for (int i = 0; i < records.Length; i++)
        {
            ZoneRecordRow row = Records[i];
            DnsResourceRecord record = ToRecord(row.Name, row.Type, row.Class, row.Ttl, row.Rdata);

            GenericRecordInfo info = record.Type switch
            {
                DnsResourceRecordType.NS => new NSRecordInfo
                {
                    GlueRecords =
                    [
                        .. Of(glue, row.Position).Select(
                            static g => ToRecord(g.Name, g.Type, g.Class, g.Ttl, g.Rdata)
                        ),
                    ],
                },
                DnsResourceRecordType.SOA => new SOARecordInfo
                {
                    UseSoaSerialDateScheme = row.SoaSerialDateScheme ?? false,
                },
                DnsResourceRecordType.SVCB or DnsResourceRecordType.HTTPS => new SVCBRecordInfo
                {
                    AutoIpv4Hint = row.SvcbAutoIpv4Hint ?? false,
                    AutoIpv6Hint = row.SvcbAutoIpv6Hint ?? false,
                },
                _ => new GenericRecordInfo(),
            };

            info.Restore(
                row.Disabled,
                row.Comments ?? "",
                row.LastModifiedAt.UtcDateTime,
                checked((uint)row.ExpiryTtl)
            );
            record.Tag = info;
            records[i] = record;
        }

        if (records.Length == 0)
            throw new InvalidDataException("it has no records");

        return records;
    }

    private static DnsResourceRecord ToHistoryRecord(ZoneHistoryRow row)
    {
        DnsResourceRecord record = ToRecord(row.Name, row.Type, row.Class, row.Ttl, row.Rdata);
        if (row.DeletedAt is DateTimeOffset deletedAt)
            record.Tag = new HistoryRecordInfo { DeletedOn = deletedAt.UtcDateTime };

        return record;
    }

    private static DnsResourceRecord ToRecord(string name, long type, long recordClass, long ttl, byte[] rdata)
    {
        DnsResourceRecordType recordType = (DnsResourceRecordType)checked((ushort)type);
        return new DnsResourceRecord(
            name,
            recordType,
            (DnsClass)checked((ushort)recordClass),
            checked((uint)ttl),
            DnsResourceRecord.ReadRecordDataFrom(recordType, rdata)
        );
    }

    private static DnssecPrivateKey ToKey(ZoneDnssecKeyRow row) =>
        DnssecPrivateKey.Load(
            StoredSettings.Enum<DnssecAlgorithm>(row.Algorithm, "DNSSEC key algorithm"),
            StoredSettings.Enum<DnssecPrivateKeyType>(row.KeyType, "DNSSEC key type"),
            StoredSettings.Enum<DnssecPrivateKeyState>(row.State, "DNSSEC key state"),
            row.StateChangedAt.UtcDateTime,
            row.StateTransitionBy.UtcDateTime,
            row.Retiring,
            checked((ushort)row.RolloverDays),
            row.PrivateKey
        );

    /// <summary>The server as given, read the way the zone file's reader reads one.</summary>
    private static NameServerAddress ToNameServer(ZoneNameServerRow row)
    {
        DnsTransportProtocol protocol =
            StoredSettings.Enum<DnsTransportProtocol>(row.Protocol, "primary server protocol");

        using MemoryStream mS = new();
        mS.WriteByte(3);
        mS.WriteByte((byte)protocol);
        mS.WriteShortString(row.Address);
        mS.Position = 0;

        using BinaryReader bR = new(mS);
        return new NameServerAddress(bR);
    }

    private NetworkAccessControl[]? AccessList(string list)
    {
        NetworkAccessControl[] acl =
        [
            .. Access.Where(row => row.List == list).Select(
                static row => new NetworkAccessControl(row.Address, checked((byte)row.PrefixLength), row.Deny)
            ),
        ];

        return acl.Length == 0 ? null : acl;
    }

    private Dictionary<string, IReadOnlyDictionary<string, IReadOnlyList<DnsResourceRecordType>>> Policies()
    {
        Dictionary<string, Dictionary<string, List<DnsResourceRecordType>>> keys = [];

        foreach (ZoneUpdatePolicyRow row in UpdatePolicies)
        {
            string keyName = row.TsigKeyName.ToLowerInvariant();
            if (!keys.TryGetValue(keyName, out Dictionary<string, List<DnsResourceRecordType>>? names))
            {
                names = [];
                keys.Add(keyName, names);
            }

            if (row.Domain is null)
                continue;

            string domain = row.Domain.ToLowerInvariant();
            if (!names.TryGetValue(domain, out List<DnsResourceRecordType>? types))
            {
                types = [];
                names.Add(domain, types);
            }

            if (row.RecordType is long recordType)
                types.Add((DnsResourceRecordType)checked((ushort)recordType));
        }

        return keys.ToDictionary(
            static key => key.Key,
            static key => (IReadOnlyDictionary<string, IReadOnlyList<DnsResourceRecordType>>)key.Value.ToDictionary(
                static name => name.Key,
                static name => (IReadOnlyList<DnsResourceRecordType>)name.Value
            )
        );
    }

    private async Task InsertAsync(SqliteConnection c, CancellationToken ct)
    {
        ZoneRow row = Zone;
        long zoneId = await ZoneCommands.InsertZoneAsync(
            c,
            row.Name,
            row.Type,
            row.Disabled,
            row.LastModifiedAt,
            row.QueryAccess,
            row.ZoneTransfer,
            row.Notify,
            row.DynamicUpdate,
            row.ExpiryAt,
            row.PrimaryTransferProtocol,
            row.PrimaryTransferTsigKeyName,
            row.ValidateZone,
            row.ValidationFailed,
            ct
        ).FirstAsync(ct);

        foreach (ZoneAccessRow access in Access)
        {
            await ZoneCommands.InsertZoneAccessAsync(
                c,
                zoneId,
                access.List,
                access.Position,
                access.Address,
                access.PrefixLength,
                access.Deny,
                ct
            ).ExecuteAsync(ct);
        }

        foreach (ZoneTsigKeyRow key in TransferTsigKeys)
            await ZoneCommands.InsertZoneTransferTsigKeyAsync(c, zoneId, key.Name, ct).ExecuteAsync(ct);

        foreach (ZoneAddressRow server in NotifyNameServers)
        {
            await ZoneCommands.InsertZoneNotifyNameServerAsync(c, zoneId, server.Position, server.Address, ct)
                .ExecuteAsync(ct);
        }

        foreach (ZoneUpdatePolicyRow policy in UpdatePolicies)
        {
            await ZoneCommands.InsertZoneUpdatePolicyAsync(
                c,
                zoneId,
                policy.Position,
                policy.TsigKeyName,
                policy.Domain,
                policy.RecordType,
                ct
            ).ExecuteAsync(ct);
        }

        foreach (ZoneNameServerRow server in PrimaryNameServers)
        {
            await ZoneCommands.InsertZonePrimaryNameServerAsync(
                c,
                zoneId,
                server.Position,
                server.Protocol,
                server.Address,
                ct
            ).ExecuteAsync(ct);
        }

        foreach (ZoneDnssecKeyRow key in DnssecKeys)
        {
            await ZoneCommands.InsertZoneDnssecKeyAsync(
                c,
                zoneId,
                key.Position,
                key.Algorithm,
                key.KeyType,
                key.State,
                key.StateChangedAt,
                key.StateTransitionBy,
                key.Retiring,
                key.RolloverDays,
                key.PrivateKey,
                ct
            ).ExecuteAsync(ct);
        }

        foreach (ZoneRecordRow record in Records)
        {
            await ZoneCommands.InsertZoneRecordAsync(
                c,
                zoneId,
                record.Position,
                record.Name,
                record.Type,
                record.Class,
                record.Ttl,
                record.Rdata,
                record.Disabled,
                record.Comments,
                record.LastModifiedAt,
                record.ExpiryTtl,
                record.SoaSerialDateScheme,
                record.SvcbAutoIpv4Hint,
                record.SvcbAutoIpv6Hint,
                ct
            ).ExecuteAsync(ct);
        }

        foreach (ZoneGlueRow glue in Glue)
        {
            await ZoneCommands.InsertZoneRecordGlueAsync(
                c,
                zoneId,
                glue.RecordPosition,
                glue.Position,
                glue.Name,
                glue.Type,
                glue.Class,
                glue.Ttl,
                glue.Rdata,
                ct
            ).ExecuteAsync(ct);
        }

        foreach (ZoneHistoryRow history in History)
        {
            await ZoneCommands.InsertZoneHistoryAsync(
                c,
                zoneId,
                history.Position,
                history.Name,
                history.Type,
                history.Class,
                history.Ttl,
                history.Rdata,
                history.DeletedAt,
                ct
            ).ExecuteAsync(ct);
        }
    }

    private static IEnumerable<ZoneAccessRow> AccessRows(string list, IReadOnlyCollection<NetworkAccessControl>? acl) =>
        (acl ?? []).Select(
            (entry, i) => new ZoneAccessRow(
                0,
                list,
                i,
                entry.NetworkAddress.Address,
                entry.NetworkAddress.PrefixLength,
                entry.Deny
            )
        );

    private static List<ZoneUpdatePolicyRow> PolicyRows(
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, IReadOnlyList<DnsResourceRecordType>>>? policies
    )
    {
        List<ZoneUpdatePolicyRow> rows = [];

        foreach ((string keyName, IReadOnlyDictionary<string, IReadOnlyList<DnsResourceRecordType>> names) in
            policies ?? new Dictionary<string, IReadOnlyDictionary<string, IReadOnlyList<DnsResourceRecordType>>>())
        {
            if (names.Count == 0)
                rows.Add(new ZoneUpdatePolicyRow(0, rows.Count, keyName, null, null));

            foreach ((string domain, IReadOnlyList<DnsResourceRecordType> types) in names)
            {
                if (types.Count == 0)
                    rows.Add(new ZoneUpdatePolicyRow(0, rows.Count, keyName, domain, null));

                foreach (DnsResourceRecordType type in types)
                    rows.Add(new ZoneUpdatePolicyRow(0, rows.Count, keyName, domain, (long)type));
            }
        }

        return rows;
    }

    private static ZoneDnssecKeyRow KeyRow(DnssecPrivateKey key, int position) =>
        new(
            0,
            position,
            (long)key.Algorithm,
            (long)key.KeyType,
            (long)key.State,
            StoredTime.From(key.StateChangedOn),
            StoredTime.From(key.StateTransitionBy),
            key.IsRetiring,
            key.RolloverDays,
            key.ExportPrivateKey()
        );

    private static ZoneHistoryRow HistoryRow(DnsResourceRecord record, int position) =>
        new(
            0,
            position,
            record.Name,
            (long)record.Type,
            (long)record.Class,
            record.TTL,
            Rdata(record.RDATA),
            record.Tag is HistoryRecordInfo info ? StoredTime.From(info.DeletedOn) : null
        );

    /// <summary>The record data in wire form, without the two-byte length the wire puts before it.</summary>
    private static byte[] Rdata(DnsResourceRecordData data)
    {
        using MemoryStream mS = new();
        data.WriteTo(mS);
        return mS.GetBuffer().AsSpan(2, (int)mS.Length - 2).ToArray();
    }

    private static T Required<T>(T? value, string what) where T : struct =>
        value ?? throw new InvalidDataException("it has no " + what);

    private static T RequiredEnum<T>(long? value, string what) where T : struct, Enum =>
        StoredSettings.Enum<T>(Required(value, what), what);

    private static Dictionary<long, List<T>> GroupedBy<T>(List<T> rows, Func<T, long> key)
    {
        Dictionary<long, List<T>> byKey = [];
        foreach (T row in rows)
        {
            if (!byKey.TryGetValue(key(row), out List<T>? list))
            {
                list = [];
                byKey.Add(key(row), list);
            }

            list.Add(row);
        }

        return byKey;
    }

    /// <summary>Reads every row of a command to a list first, then groups them by zone.</summary>
    private static async Task<Dictionary<long, List<T>>> ByZoneAsync<T>(
        IAsyncEnumerable<T> command,
        Func<T, long> zoneId,
        CancellationToken cancellationToken
    ) =>
        GroupedBy(await command.ToListAsync(cancellationToken), zoneId);

    private static List<T> Of<T>(Dictionary<long, List<T>> rows, long key) =>
        rows.TryGetValue(key, out List<T>? list) ? list : [];
}
