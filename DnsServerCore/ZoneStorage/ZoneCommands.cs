#nullable enable

using System;
using System.Collections.Generic;
using System.Net;
using System.Threading;
using DnsServerCore.Data;
using JMW.Database.Sqlite.Abstractions;
using Microsoft.Data.Sqlite;

namespace DnsServerCore.ZoneStorage;

/// <param name="Type">An <see cref="Dns.Zones.AuthZoneType"/>.</param>
/// <param name="QueryAccess">An <see cref="Dns.Zones.AuthZoneQueryAccess"/>.</param>
/// <param name="ZoneTransfer">An <see cref="Dns.Zones.AuthZoneTransfer"/>; null for a stub zone.</param>
/// <param name="Notify">An <see cref="Dns.Zones.AuthZoneNotify"/>; null for a stub zone.</param>
/// <param name="DynamicUpdate">An <see cref="Dns.Zones.AuthZoneUpdate"/>; null for a stub zone.</param>
/// <param name="PrimaryTransferProtocol">A <see cref="TechnitiumLibrary.Net.Dns.DnsTransportProtocol"/>.</param>
internal sealed record ZoneRow(
    long Id,
    string Name,
    long Type,
    bool Disabled,
    DateTimeOffset LastModifiedAt,
    long QueryAccess,
    long? ZoneTransfer,
    long? Notify,
    long? DynamicUpdate,
    DateTimeOffset? ExpiryAt,
    long? PrimaryTransferProtocol,
    string? PrimaryTransferTsigKeyName,
    bool? ValidateZone,
    bool? ValidationFailed
);

/// <param name="List">query, transfer, or update.</param>
internal sealed record ZoneAccessRow(
    long ZoneId,
    string List,
    long Position,
    IPAddress Address,
    long PrefixLength,
    bool Deny
);

internal sealed record ZoneTsigKeyRow(long ZoneId, string Name);

internal sealed record ZoneAddressRow(long ZoneId, long Position, IPAddress Address);

/// <param name="RecordType">A <see cref="TechnitiumLibrary.Net.Dns.ResourceRecords.DnsResourceRecordType"/>.</param>
internal sealed record ZoneUpdatePolicyRow(
    long ZoneId,
    long Position,
    string TsigKeyName,
    string? Domain,
    long? RecordType
);

/// <param name="Protocol">A <see cref="TechnitiumLibrary.Net.Dns.DnsTransportProtocol"/>.</param>
internal sealed record ZoneNameServerRow(long ZoneId, long Position, long Protocol, string Address);

/// <param name="Algorithm">A <see cref="TechnitiumLibrary.Net.Dns.ResourceRecords.DnssecAlgorithm"/>.</param>
/// <param name="KeyType">A <see cref="Dns.Dnssec.DnssecPrivateKeyType"/>.</param>
/// <param name="State">A <see cref="Dns.Dnssec.DnssecPrivateKeyState"/>.</param>
/// <param name="PrivateKey">The key material, unencrypted, as the zone file wrote it.</param>
internal sealed record ZoneDnssecKeyRow(
    long ZoneId,
    long Position,
    long Algorithm,
    long KeyType,
    long State,
    DateTimeOffset StateChangedAt,
    DateTimeOffset StateTransitionBy,
    bool Retiring,
    long RolloverDays,
    byte[] PrivateKey
);

/// <param name="Rdata">The record data in DNS wire form, with no length prefix.</param>
internal sealed record ZoneRecordRow(
    long ZoneId,
    long Position,
    string Name,
    long Type,
    long Class,
    long Ttl,
    byte[] Rdata,
    bool Disabled,
    string? Comments,
    DateTimeOffset LastModifiedAt,
    long ExpiryTtl,
    bool? SoaSerialDateScheme,
    bool? SvcbAutoIpv4Hint,
    bool? SvcbAutoIpv6Hint
);

internal sealed record ZoneGlueRow(
    long ZoneId,
    long RecordPosition,
    long Position,
    string Name,
    long Type,
    long Class,
    long Ttl,
    byte[] Rdata
);

internal sealed record ZoneHistoryRow(
    long ZoneId,
    long Position,
    string Name,
    long Type,
    long Class,
    long Ttl,
    byte[] Rdata,
    DateTimeOffset? DeletedAt
);

[CommandDatabase(DatabaseName.Porter)]
internal static partial class ZoneCommands
{
    /// <summary>When upstream's zone files were imported; no row before that.</summary>
    [DatabaseCommand("Sql/SelectZoneImport.sql")]
    public static partial IAsyncEnumerable<DateTimeOffset> SelectZoneImportAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/InsertZoneImport.sql")]
    public static partial IAsyncEnumerable<NoRows> InsertZoneImportAsync(
        SqliteConnection connection,
        DateTimeOffset importedAt,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/SelectZones.sql")]
    public static partial IAsyncEnumerable<ZoneRow> SelectZonesAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken
    );

    /// <summary>Deletes every zone and, through the foreign keys, everything each holds.</summary>
    [DatabaseCommand("Sql/DeleteZones.sql")]
    public static partial IAsyncEnumerable<NoRows> DeleteZonesAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken
    );

    /// <summary>Deletes the zone of that name, in any case, and everything it holds.</summary>
    [DatabaseCommand("Sql/DeleteZone.sql")]
    public static partial IAsyncEnumerable<NoRows> DeleteZoneAsync(
        SqliteConnection connection,
        string name,
        CancellationToken cancellationToken
    );

    /// <returns>The new zone's id.</returns>
    [DatabaseCommand("Sql/InsertZone.sql")]
    public static partial IAsyncEnumerable<long> InsertZoneAsync(
        SqliteConnection connection,
        string name,
        long type,
        bool disabled,
        DateTimeOffset lastModifiedAt,
        long queryAccess,
        long? zoneTransfer,
        long? notify,
        long? dynamicUpdate,
        DateTimeOffset? expiryAt,
        long? primaryTransferProtocol,
        string? primaryTransferTsigKeyName,
        bool? validateZone,
        bool? validationFailed,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/SelectZoneAccess.sql")]
    public static partial IAsyncEnumerable<ZoneAccessRow> SelectZoneAccessAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/InsertZoneAccess.sql")]
    public static partial IAsyncEnumerable<NoRows> InsertZoneAccessAsync(
        SqliteConnection connection,
        long zoneId,
        string list,
        long position,
        IPAddress address,
        long prefixLength,
        bool deny,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/SelectZoneTransferTsigKeys.sql")]
    public static partial IAsyncEnumerable<ZoneTsigKeyRow> SelectZoneTransferTsigKeysAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/InsertZoneTransferTsigKey.sql")]
    public static partial IAsyncEnumerable<NoRows> InsertZoneTransferTsigKeyAsync(
        SqliteConnection connection,
        long zoneId,
        string name,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/SelectZoneNotifyNameServers.sql")]
    public static partial IAsyncEnumerable<ZoneAddressRow> SelectZoneNotifyNameServersAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/InsertZoneNotifyNameServer.sql")]
    public static partial IAsyncEnumerable<NoRows> InsertZoneNotifyNameServerAsync(
        SqliteConnection connection,
        long zoneId,
        long position,
        IPAddress address,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/SelectZoneUpdatePolicies.sql")]
    public static partial IAsyncEnumerable<ZoneUpdatePolicyRow> SelectZoneUpdatePoliciesAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/InsertZoneUpdatePolicy.sql")]
    public static partial IAsyncEnumerable<NoRows> InsertZoneUpdatePolicyAsync(
        SqliteConnection connection,
        long zoneId,
        long position,
        string tsigKeyName,
        string? domain,
        long? recordType,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/SelectZonePrimaryNameServers.sql")]
    public static partial IAsyncEnumerable<ZoneNameServerRow> SelectZonePrimaryNameServersAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/InsertZonePrimaryNameServer.sql")]
    public static partial IAsyncEnumerable<NoRows> InsertZonePrimaryNameServerAsync(
        SqliteConnection connection,
        long zoneId,
        long position,
        long protocol,
        string address,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/SelectZoneDnssecKeys.sql")]
    public static partial IAsyncEnumerable<ZoneDnssecKeyRow> SelectZoneDnssecKeysAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/InsertZoneDnssecKey.sql")]
    public static partial IAsyncEnumerable<NoRows> InsertZoneDnssecKeyAsync(
        SqliteConnection connection,
        long zoneId,
        long position,
        long algorithm,
        long keyType,
        long state,
        DateTimeOffset stateChangedAt,
        DateTimeOffset stateTransitionBy,
        bool retiring,
        long rolloverDays,
        byte[] privateKey,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/SelectZoneRecords.sql")]
    public static partial IAsyncEnumerable<ZoneRecordRow> SelectZoneRecordsAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/InsertZoneRecord.sql")]
    public static partial IAsyncEnumerable<NoRows> InsertZoneRecordAsync(
        SqliteConnection connection,
        long zoneId,
        long position,
        string name,
        long type,
        long recordClass,
        long ttl,
        byte[] rdata,
        bool disabled,
        string? comments,
        DateTimeOffset lastModifiedAt,
        long expiryTtl,
        bool? soaSerialDateScheme,
        bool? svcbAutoIpv4Hint,
        bool? svcbAutoIpv6Hint,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/SelectZoneRecordGlue.sql")]
    public static partial IAsyncEnumerable<ZoneGlueRow> SelectZoneRecordGlueAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/InsertZoneRecordGlue.sql")]
    public static partial IAsyncEnumerable<NoRows> InsertZoneRecordGlueAsync(
        SqliteConnection connection,
        long zoneId,
        long recordPosition,
        long position,
        string name,
        long type,
        long recordClass,
        long ttl,
        byte[] rdata,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/SelectZoneHistory.sql")]
    public static partial IAsyncEnumerable<ZoneHistoryRow> SelectZoneHistoryAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/InsertZoneHistory.sql")]
    public static partial IAsyncEnumerable<NoRows> InsertZoneHistoryAsync(
        SqliteConnection connection,
        long zoneId,
        long position,
        string name,
        long type,
        long recordClass,
        long ttl,
        byte[] rdata,
        DateTimeOffset? deletedAt,
        CancellationToken cancellationToken
    );
}
