#nullable enable

using System;
using System.Collections.Generic;
using System.Threading;
using DnsServerCore.Data;
using JMW.Database.Sqlite.Abstractions;
using Microsoft.Data.Sqlite;

namespace DnsServerCore.Devices;

internal sealed record VendorRegistryStateRow(
    long RefreshIntervalDays,
    DateTimeOffset? RefreshedAt,
    DateTimeOffset? StoredAt,
    string? LastError,
    long Failures,
    DateTimeOffset? LastFailureAt
);

/// <param name="Registry">The registry's name, such as MA-L.</param>
/// <param name="CsvGzip">The file IEEE sent, gzipped.</param>
internal sealed record VendorRegistryFileRow(string Registry, byte[] CsvGzip);

[CommandDatabase(DatabaseName.Porter)]
internal static partial class VendorRegistryCommands
{
    /// <summary>The one row of state, or none before the first save.</summary>
    [DatabaseCommand("Sql/SelectVendorRegistryState.sql")]
    public static partial IAsyncEnumerable<VendorRegistryStateRow> SelectVendorRegistryStateAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/UpsertVendorRegistryState.sql")]
    public static partial IAsyncEnumerable<NoRows> UpsertVendorRegistryStateAsync(
        SqliteConnection connection,
        long refreshIntervalDays,
        DateTimeOffset? refreshedAt,
        DateTimeOffset? storedAt,
        string? lastError,
        long failures,
        DateTimeOffset? lastFailureAt,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/SelectVendorRegistryFiles.sql")]
    public static partial IAsyncEnumerable<VendorRegistryFileRow> SelectVendorRegistryFilesAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/DeleteVendorRegistryFiles.sql")]
    public static partial IAsyncEnumerable<NoRows> DeleteVendorRegistryFilesAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/InsertVendorRegistryFile.sql")]
    public static partial IAsyncEnumerable<NoRows> InsertVendorRegistryFileAsync(
        SqliteConnection connection,
        string registry,
        byte[] csvGzip,
        CancellationToken cancellationToken
    );
}
