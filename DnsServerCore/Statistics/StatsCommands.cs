#nullable enable

using System;
using System.Collections.Generic;
using System.Net;
using System.Threading;
using DnsServerCore.Data;
using JMW.Database.Sqlite.Abstractions;
using Microsoft.Data.Sqlite;

namespace DnsServerCore.Statistics;

/// <summary>One minute's counts, or one day's.</summary>
/// <param name="Clients">The clients seen, which in a day's summary can pass the client rows it keeps.</param>
internal sealed record StatPeriodRow(
    long Id,
    DateTimeOffset StartsAt,
    long Queries,
    long NoError,
    long ServerFailure,
    long NxDomain,
    long Refused,
    long Authoritative,
    long Recursive,
    long Cached,
    long Blocked,
    long Dropped,
    long Clients
);

/// <param name="Blocked">True for a name that was blocked, false for one answered without an error.</param>
internal sealed record StatDomainRow(long PeriodId, bool Blocked, string Name, long Hits);

/// <param name="Type">The DNS record type's number.</param>
internal sealed record StatQueryTypeRow(long PeriodId, long Type, long Hits);

/// <param name="Protocol">A DnsTransportProtocol.</param>
internal sealed record StatProtocolRow(long PeriodId, long Protocol, long Hits);

/// <param name="OtherHits">Queries over every protocol but UDP.</param>
internal sealed record StatClientRow(long PeriodId, IPAddress Address, long UdpHits, long OtherHits);

[CommandDatabase(DatabaseName.History)]
internal static partial class StatsCommands
{
    /// <summary>A period of one minute.</summary>
    public const long MinuteSpan = 1;

    /// <summary>A period of one day.</summary>
    public const long DaySpan = 1440;

    /// <summary>When upstream's stat files were imported; no row before that.</summary>
    [DatabaseCommand("Sql/SelectStatsImport.sql")]
    public static partial IAsyncEnumerable<DateTimeOffset> SelectStatsImportAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken
    );

    /// <summary>Records the import. A later call changes nothing.</summary>
    [DatabaseCommand("Sql/InsertStatsImport.sql")]
    public static partial IAsyncEnumerable<NoRows> InsertStatsImportAsync(
        SqliteConnection connection,
        DateTimeOffset importedAt,
        CancellationToken cancellationToken
    );

    /// <summary>The periods of that span that start in the range, oldest first.</summary>
    [DatabaseCommand("Sql/SelectStatPeriods.sql")]
    public static partial IAsyncEnumerable<StatPeriodRow> SelectStatPeriodsAsync(
        SqliteConnection connection,
        long spanMinutes,
        DateTimeOffset startsFrom,
        DateTimeOffset startsBefore,
        CancellationToken cancellationToken
    );

    /// <summary>When each period of that span starts, oldest first.</summary>
    [DatabaseCommand("Sql/SelectStatPeriodStarts.sql")]
    public static partial IAsyncEnumerable<DateTimeOffset> SelectStatPeriodStartsAsync(
        SqliteConnection connection,
        long spanMinutes,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/SelectStatDomains.sql")]
    public static partial IAsyncEnumerable<StatDomainRow> SelectStatDomainsAsync(
        SqliteConnection connection,
        long spanMinutes,
        DateTimeOffset startsFrom,
        DateTimeOffset startsBefore,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/SelectStatQueryTypes.sql")]
    public static partial IAsyncEnumerable<StatQueryTypeRow> SelectStatQueryTypesAsync(
        SqliteConnection connection,
        long spanMinutes,
        DateTimeOffset startsFrom,
        DateTimeOffset startsBefore,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/SelectStatProtocols.sql")]
    public static partial IAsyncEnumerable<StatProtocolRow> SelectStatProtocolsAsync(
        SqliteConnection connection,
        long spanMinutes,
        DateTimeOffset startsFrom,
        DateTimeOffset startsBefore,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/SelectStatClients.sql")]
    public static partial IAsyncEnumerable<StatClientRow> SelectStatClientsAsync(
        SqliteConnection connection,
        long spanMinutes,
        DateTimeOffset startsFrom,
        DateTimeOffset startsBefore,
        CancellationToken cancellationToken
    );

    /// <returns>The new period's id.</returns>
    [DatabaseCommand("Sql/InsertStatPeriod.sql")]
    public static partial IAsyncEnumerable<long> InsertStatPeriodAsync(
        SqliteConnection connection,
        long spanMinutes,
        DateTimeOffset startsAt,
        long queries,
        long noError,
        long serverFailure,
        long nxDomain,
        long refused,
        long authoritative,
        long recursive,
        long cached,
        long blocked,
        long dropped,
        long clients,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/InsertStatDomain.sql")]
    public static partial IAsyncEnumerable<NoRows> InsertStatDomainAsync(
        SqliteConnection connection,
        long periodId,
        bool blocked,
        string name,
        long hits,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/InsertStatQueryType.sql")]
    public static partial IAsyncEnumerable<NoRows> InsertStatQueryTypeAsync(
        SqliteConnection connection,
        long periodId,
        long type,
        long hits,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/InsertStatProtocol.sql")]
    public static partial IAsyncEnumerable<NoRows> InsertStatProtocolAsync(
        SqliteConnection connection,
        long periodId,
        long protocol,
        long hits,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/InsertStatClient.sql")]
    public static partial IAsyncEnumerable<NoRows> InsertStatClientAsync(
        SqliteConnection connection,
        long periodId,
        IPAddress address,
        long udpHits,
        long otherHits,
        CancellationToken cancellationToken
    );

    /// <summary>Deletes the period of that span and start, and everything it holds.</summary>
    [DatabaseCommand("Sql/DeleteStatPeriod.sql")]
    public static partial IAsyncEnumerable<NoRows> DeleteStatPeriodAsync(
        SqliteConnection connection,
        long spanMinutes,
        DateTimeOffset startsAt,
        CancellationToken cancellationToken
    );

    /// <summary>Deletes the periods of that span that start before the time.</summary>
    [DatabaseCommand("Sql/DeleteStatPeriodsBefore.sql")]
    public static partial IAsyncEnumerable<NoRows> DeleteStatPeriodsBeforeAsync(
        SqliteConnection connection,
        long spanMinutes,
        DateTimeOffset startsBefore,
        CancellationToken cancellationToken
    );

    /// <summary>Deletes every period and, through the foreign keys, everything each holds.</summary>
    [DatabaseCommand("Sql/DeleteStatPeriods.sql")]
    public static partial IAsyncEnumerable<NoRows> DeleteStatPeriodsAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken
    );
}
