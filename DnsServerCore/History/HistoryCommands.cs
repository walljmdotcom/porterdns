#nullable enable

using System;
using System.Collections.Generic;
using System.Threading;
using DnsServerCore.Data;
using JMW.Database.Sqlite.Abstractions;
using Microsoft.Data.Sqlite;

namespace DnsServerCore.History;

/// <summary>One finished query, answered or dropped, as the queries table keeps it.</summary>
/// <param name="DeviceId">Null when the client isn't a known device, or history hides addresses.</param>
/// <param name="Client">The client's address. Null when history hides addresses.</param>
/// <param name="Type">The DNS record type's number.</param>
/// <param name="Result">A <see cref="QueryResult"/>.</param>
/// <param name="Rcode">The response code's number; null for a dropped query, which got no response.</param>
/// <param name="Protocol">A DnsTransportProtocol.</param>
/// <param name="Answer">A JSON array of the answer's first records, each { type, ttl, data }.</param>
/// <param name="BlockedSource">A <see cref="BlockedBy"/>, or null.</param>
/// <param name="Via">
/// Where a resolved or cached answer came from: the forwarder's address as configured, or
/// <see cref="Dns.AnswerSource.RootServersVia"/> for the root servers. Null when nothing says.
/// </param>
internal sealed record QueryRow(
    long Id,
    DateTimeOffset At,
    string? DeviceId,
    string? Client,
    string Name,
    long Type,
    long Result,
    long? Rcode,
    long Protocol,
    long DurationUs,
    string? Answer,
    long? BlockedSource,
    long? BlockedListId,
    long? BlockedRuleId,
    string? BlockedRule,
    string? Via
);

internal sealed record QueryCountRow(long Result, long? Queries);

/// <param name="FirstAt">Unix milliseconds.</param>
/// <param name="LastAt">Unix milliseconds.</param>
internal sealed record QueryTimesRow(long? FirstAt, long? LastAt);

internal sealed record StatResultTotalsRow(long? Local, long? Cached, long? Resolved, long? Blocked, long? Dropped);

/// <summary>The counts of every device in one 15 minutes, summed.</summary>
internal sealed record StatBucketRow(
    DateTimeOffset Start,
    long? Local,
    long? Cached,
    long? Resolved,
    long? Blocked,
    long? Dropped,
    long? NoError,
    long? NxDomain,
    long? ServerFailure,
    long? Refused
);

internal sealed record StatDeviceRow(string DeviceId, long? Queries, long? Blocked);

internal sealed record TopDomainRow(string Name, long? Queries, long? Blocked);

/// <param name="LastId">The newest blocked query for the name, whose list or rule stands for the rest.</param>
internal sealed record TopBlockedDomainRow(string Name, long? Queries, long? LastId);

internal sealed record QueryBlockingRow(
    long? BlockedSource,
    long? BlockedListId,
    long? BlockedRuleId,
    string? BlockedRule
);

internal sealed record DomainTotalsRow(long? Queries, long? Clients, long? Blocked);

/// <summary>One name's queries among those a filter matched, and what blocked the newest blocked one.</summary>
/// <param name="Devices">
/// Distinct clients: a known device by its id, any other client by its address, or by its hash while history hides
/// addresses.
/// </param>
/// <param name="FirstAt">Unix milliseconds.</param>
/// <param name="LastAt">Unix milliseconds.</param>
/// <param name="BlockedSource">A <see cref="BlockedBy"/>, or null when none was blocked.</param>
internal sealed record QueryDomainRow(
    string Name,
    long? Queries,
    long? Devices,
    long? FirstAt,
    long? LastAt,
    long? Local,
    long? Resolved,
    long? Cached,
    long? Blocked,
    long? Dropped,
    long? BlockedSource,
    long? BlockedListId,
    long? BlockedRuleId,
    string? BlockedRule
);

/// <summary>The query log and the 15-minute statistics in history.db.</summary>
[CommandDatabase(DatabaseName.History)]
internal static partial class HistoryCommands
{
    /// <summary>The newest query's id, or null when there are none.</summary>
    [DatabaseCommand("Sql/SelectMaxQueryId.sql")]
    public static partial IAsyncEnumerable<long?> SelectMaxQueryIdAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/InsertQuery.sql")]
    public static partial IAsyncEnumerable<NoRows> InsertQueryAsync(
        SqliteConnection connection,
        long id,
        DateTimeOffset at,
        string? deviceId,
        string? client,
        byte[]? clientHash,
        string name,
        string reversedName,
        long type,
        long result,
        long? rcode,
        long protocol,
        long durationUs,
        string? answer,
        long? blockedSource,
        long? blockedListId,
        long? blockedRuleId,
        string? blockedRule,
        string? via,
        CancellationToken cancellationToken
    );

    /// <summary>Adds the counts to the bucket's, making the bucket when it isn't there.</summary>
    [DatabaseCommand("Sql/UpsertStatBucket.sql")]
    public static partial IAsyncEnumerable<NoRows> UpsertStatBucketAsync(
        SqliteConnection connection,
        DateTimeOffset start,
        string deviceId,
        long local,
        long cached,
        long resolved,
        long blocked,
        long dropped,
        long noError,
        long nxDomain,
        long serverFailure,
        long refused,
        CancellationToken cancellationToken
    );

    /// <summary>The first query at or after a time, by which a time range becomes a range of ids.</summary>
    [DatabaseCommand("Sql/SelectQueryIdAtOrAfter.sql")]
    public static partial IAsyncEnumerable<long> SelectQueryIdAtOrAfterAsync(
        SqliteConnection connection,
        DateTimeOffset at,
        CancellationToken cancellationToken
    );

    /// <summary>The last query before a time.</summary>
    [DatabaseCommand("Sql/SelectQueryIdBefore.sql")]
    public static partial IAsyncEnumerable<long> SelectQueryIdBeforeAsync(
        SqliteConnection connection,
        DateTimeOffset at,
        CancellationToken cancellationToken
    );

    /// <summary>Queries in a range of ids, newest first. A null filter matches everything.</summary>
    [DatabaseCommand("Sql/SelectQueries.sql")]
    public static partial IAsyncEnumerable<QueryRow> SelectQueriesAsync(
        SqliteConnection connection,
        long firstId,
        long lastId,
        long? result,
        long? type,
        long? rcode,
        long? protocol,
        long limit,
        CancellationToken cancellationToken
    );

    /// <summary>One device's queries, read through its index. A null name range matches every name.</summary>
    [DatabaseCommand("Sql/SelectQueriesByDevice.sql")]
    public static partial IAsyncEnumerable<QueryRow> SelectQueriesByDeviceAsync(
        SqliteConnection connection,
        string deviceId,
        long firstId,
        long lastId,
        string? nameFrom,
        string? nameBefore,
        long? result,
        long? type,
        long? rcode,
        long? protocol,
        long limit,
        CancellationToken cancellationToken
    );

    /// <summary>Queries for a name and its subdomains, as a range of reversed names.</summary>
    [DatabaseCommand("Sql/SelectQueriesByDomain.sql")]
    public static partial IAsyncEnumerable<QueryRow> SelectQueriesByDomainAsync(
        SqliteConnection connection,
        string nameFrom,
        string nameBefore,
        long firstId,
        long lastId,
        long? result,
        long? type,
        long? rcode,
        long? protocol,
        long limit,
        CancellationToken cancellationToken
    );

    /// <summary>How many queries in a range of ids ended each way. Reads every row in the range.</summary>
    [DatabaseCommand("Sql/SelectQueryCounts.sql")]
    public static partial IAsyncEnumerable<QueryCountRow> SelectQueryCountsAsync(
        SqliteConnection connection,
        long firstId,
        long lastId,
        long? type,
        long? rcode,
        long? protocol,
        CancellationToken cancellationToken
    );

    /// <summary>How many of one device's queries in a range of ids ended each way, read through its index.</summary>
    [DatabaseCommand("Sql/SelectQueryCountsByDevice.sql")]
    public static partial IAsyncEnumerable<QueryCountRow> SelectQueryCountsByDeviceAsync(
        SqliteConnection connection,
        string deviceId,
        long firstId,
        long lastId,
        long? type,
        long? rcode,
        long? protocol,
        CancellationToken cancellationToken
    );

    /// <summary>
    /// How many queries for a name and its subdomains in a range of ids ended each way, read through the reversed
    /// name index.
    /// </summary>
    [DatabaseCommand("Sql/SelectQueryCountsByDomain.sql")]
    public static partial IAsyncEnumerable<QueryCountRow> SelectQueryCountsByDomainAsync(
        SqliteConnection connection,
        string nameFrom,
        string nameBefore,
        long firstId,
        long lastId,
        string? deviceId,
        long? type,
        long? rcode,
        long? protocol,
        CancellationToken cancellationToken
    );

    /// <summary>
    /// The names queries in a range of ids asked for, most asked first, then by name. Reads every row in the range.
    /// A page starts after the name <paramref name="afterName"/> asked <paramref name="afterQueries"/> times, or at
    /// the first when that is null.
    /// </summary>
    [DatabaseCommand("Sql/SelectQueryDomains.sql")]
    public static partial IAsyncEnumerable<QueryDomainRow> SelectQueryDomainsAsync(
        SqliteConnection connection,
        long firstId,
        long lastId,
        long? result,
        long? type,
        long? rcode,
        long? protocol,
        long? afterQueries,
        string? afterName,
        long limit,
        CancellationToken cancellationToken
    );

    /// <summary>The names one device asked for, read as <see cref="SelectQueryDomainsAsync"/> reads them, through
    /// its index.</summary>
    [DatabaseCommand("Sql/SelectQueryDomainsByDevice.sql")]
    public static partial IAsyncEnumerable<QueryDomainRow> SelectQueryDomainsByDeviceAsync(
        SqliteConnection connection,
        string deviceId,
        long firstId,
        long lastId,
        long? result,
        long? type,
        long? rcode,
        long? protocol,
        long? afterQueries,
        string? afterName,
        long limit,
        CancellationToken cancellationToken
    );

    /// <summary>
    /// A name and its subdomains, read as <see cref="SelectQueryDomainsAsync"/> reads them, through the reversed name
    /// index.
    /// </summary>
    [DatabaseCommand("Sql/SelectQueryDomainsByDomain.sql")]
    public static partial IAsyncEnumerable<QueryDomainRow> SelectQueryDomainsByDomainAsync(
        SqliteConnection connection,
        string nameFrom,
        string nameBefore,
        long firstId,
        long lastId,
        string? deviceId,
        long? result,
        long? type,
        long? rcode,
        long? protocol,
        long? afterQueries,
        string? afterName,
        long limit,
        CancellationToken cancellationToken
    );

    /// <summary>When the oldest and newest stored queries were answered, both null when there are none.</summary>
    [DatabaseCommand("Sql/SelectQueryTimes.sql")]
    public static partial IAsyncEnumerable<QueryTimesRow> SelectQueryTimesAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken
    );

    /// <summary>The 15-minute counts in a range summed by result, for one device or for all.</summary>
    [DatabaseCommand("Sql/SelectStatResultTotals.sql")]
    public static partial IAsyncEnumerable<StatResultTotalsRow> SelectStatResultTotalsAsync(
        SqliteConnection connection,
        DateTimeOffset from,
        DateTimeOffset before,
        string? deviceId,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/DeleteQueries.sql")]
    public static partial IAsyncEnumerable<NoRows> DeleteQueriesAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/DeleteQueriesBefore.sql")]
    public static partial IAsyncEnumerable<NoRows> DeleteQueriesBeforeAsync(
        SqliteConnection connection,
        DateTimeOffset before,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/DeleteStatBuckets.sql")]
    public static partial IAsyncEnumerable<NoRows> DeleteStatBucketsAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/DeleteStatBucketsBefore.sql")]
    public static partial IAsyncEnumerable<NoRows> DeleteStatBucketsBeforeAsync(
        SqliteConnection connection,
        DateTimeOffset before,
        CancellationToken cancellationToken
    );

    /// <summary>Each 15 minutes in the range that has counts, oldest first, for one device or for all.</summary>
    [DatabaseCommand("Sql/SelectStatBuckets.sql")]
    public static partial IAsyncEnumerable<StatBucketRow> SelectStatBucketsAsync(
        SqliteConnection connection,
        DateTimeOffset from,
        DateTimeOffset before,
        string? deviceId,
        CancellationToken cancellationToken
    );

    /// <summary>How many known devices asked anything in the range.</summary>
    [DatabaseCommand("Sql/SelectStatDeviceCount.sql")]
    public static partial IAsyncEnumerable<long?> SelectStatDeviceCountAsync(
        SqliteConnection connection,
        DateTimeOffset from,
        DateTimeOffset before,
        CancellationToken cancellationToken
    );

    /// <summary>The devices that asked the most in the range.</summary>
    [DatabaseCommand("Sql/SelectStatDevices.sql")]
    public static partial IAsyncEnumerable<StatDeviceRow> SelectStatDevicesAsync(
        SqliteConnection connection,
        DateTimeOffset from,
        DateTimeOffset before,
        long limit,
        CancellationToken cancellationToken
    );

    /// <summary>
    /// The names asked for most: the whole days from <paramref name="daysFrom"/> to before
    /// <paramref name="daysBefore"/> from the daily sums, and the rows in the two id ranges at either end.
    /// </summary>
    [DatabaseCommand("Sql/SelectTopDomains.sql")]
    public static partial IAsyncEnumerable<TopDomainRow> SelectTopDomainsAsync(
        SqliteConnection connection,
        DateTimeOffset daysFrom,
        DateTimeOffset daysBefore,
        long headFirstId,
        long headLastId,
        long tailFirstId,
        long tailLastId,
        long limit,
        CancellationToken cancellationToken
    );

    /// <summary>The names blocked most, read as <see cref="SelectTopDomainsAsync"/> reads them.</summary>
    [DatabaseCommand("Sql/SelectTopBlockedDomains.sql")]
    public static partial IAsyncEnumerable<TopBlockedDomainRow> SelectTopBlockedDomainsAsync(
        SqliteConnection connection,
        DateTimeOffset daysFrom,
        DateTimeOffset daysBefore,
        long headFirstId,
        long headLastId,
        long tailFirstId,
        long tailLastId,
        long limit,
        CancellationToken cancellationToken
    );

    /// <summary>The names one device asked for most in a range of ids, read through its index.</summary>
    [DatabaseCommand("Sql/SelectTopDomainsByDevice.sql")]
    public static partial IAsyncEnumerable<TopDomainRow> SelectTopDomainsByDeviceAsync(
        SqliteConnection connection,
        string deviceId,
        long firstId,
        long lastId,
        long limit,
        CancellationToken cancellationToken
    );

    /// <summary>The names blocked most for one device in a range of ids, read through its index.</summary>
    [DatabaseCommand("Sql/SelectTopBlockedDomainsByDevice.sql")]
    public static partial IAsyncEnumerable<TopBlockedDomainRow> SelectTopBlockedDomainsByDeviceAsync(
        SqliteConnection connection,
        string deviceId,
        long firstId,
        long lastId,
        long limit,
        CancellationToken cancellationToken
    );

    /// <summary>Adds one day's queries for a name to its daily sums.</summary>
    [DatabaseCommand("Sql/UpsertDomainDay.sql")]
    public static partial IAsyncEnumerable<NoRows> UpsertDomainDayAsync(
        SqliteConnection connection,
        DateTimeOffset day,
        string name,
        long queries,
        long blocked,
        long? lastBlockedId,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/DeleteDomainDays.sql")]
    public static partial IAsyncEnumerable<NoRows> DeleteDomainDaysAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/DeleteDomainDaysBefore.sql")]
    public static partial IAsyncEnumerable<NoRows> DeleteDomainDaysBeforeAsync(
        SqliteConnection connection,
        DateTimeOffset before,
        CancellationToken cancellationToken
    );

    /// <summary>What blocked one query.</summary>
    [DatabaseCommand("Sql/SelectQueryBlocking.sql")]
    public static partial IAsyncEnumerable<QueryBlockingRow> SelectQueryBlockingAsync(
        SqliteConnection connection,
        long id,
        CancellationToken cancellationToken
    );

    /// <summary>How often a name and its subdomains were asked for, by how many clients, and how often blocked.
    /// </summary>
    [DatabaseCommand("Sql/SelectDomainTotals.sql")]
    public static partial IAsyncEnumerable<DomainTotalsRow> SelectDomainTotalsAsync(
        SqliteConnection connection,
        string nameFrom,
        string nameBefore,
        long firstId,
        long lastId,
        CancellationToken cancellationToken
    );
}

/// <param name="AddressKey">The key of the hash that stands in for a hidden address.</param>
/// <param name="LokiUrl">Where the server log is also sent; empty sends it nowhere.</param>
internal sealed record HistoryOptionsRow(
    bool LogQueries,
    long QueryDays,
    long StatDays,
    bool HideAddresses,
    byte[] AddressKey,
    string LokiUrl
);

/// <summary>What history keeps, which is a setting and so lives in porter.db.</summary>
[CommandDatabase(DatabaseName.Porter)]
internal static partial class HistoryOptionsCommands
{
    [DatabaseCommand("Sql/SelectHistoryOptions.sql")]
    public static partial IAsyncEnumerable<HistoryOptionsRow> SelectHistoryOptionsAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/UpdateHistoryOptions.sql")]
    public static partial IAsyncEnumerable<NoRows> UpdateHistoryOptionsAsync(
        SqliteConnection connection,
        bool logQueries,
        long queryDays,
        long statDays,
        bool hideAddresses,
        string lokiUrl,
        CancellationToken cancellationToken
    );
}
