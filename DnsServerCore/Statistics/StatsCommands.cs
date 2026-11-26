#nullable enable

using System;
using System.Collections.Generic;
using System.Threading;
using DnsServerCore.Data;
using JMW.Database.Sqlite.Abstractions;
using Microsoft.Data.Sqlite;

namespace DnsServerCore.Statistics;

[CommandDatabase(DatabaseName.History)]
internal static partial class StatsCommands
{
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
}
