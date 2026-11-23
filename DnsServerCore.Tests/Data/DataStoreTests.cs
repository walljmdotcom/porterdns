using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DnsServerCore.Api;
using DnsServerCore.Data;
using DnsServerCore.Tests.Auth;
using DnsServerCore.Tests.Devices;
using DnsServerCore.Tests.Dhcp;
using DnsServerCore.Tests.EndToEnd;
using JMW.Database.Sqlite.Abstractions;
using JMW.Migrations.Sqlite;
using Microsoft.Data.Sqlite;
using Xunit;

namespace DnsServerCore.Tests.Data;

/// <summary>Opening porter.db: the connection settings, migrations applied once, and a migration that fails.</summary>
public sealed class DataStoreTests
{
    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    [Fact]
    public async Task EveryConnection_UsesWal_ForeignKeys_ABusyTimeout_AndNormalSync()
    {
        using ConfigFolder folder = new();
        DataStore data = await DataStore.OpenAsync(folder.Path, CancellationToken);

        foreach (SqliteDataSource database in (SqliteDataSource[])[data.Porter, data.Porter, data.History])
        {
            await using SqliteConnection connection = await database.OpenConnectionAsync(CancellationToken);
            Assert.Equal("wal", await ScalarAsync(connection, "PRAGMA journal_mode"));
            Assert.Equal(1L, await ScalarAsync(connection, "PRAGMA foreign_keys"));
            Assert.Equal(5000L, await ScalarAsync(connection, "PRAGMA busy_timeout"));
            Assert.Equal(1L, await ScalarAsync(connection, "PRAGMA synchronous"));
        }

        Assert.True(File.Exists(folder.PathOf("porter.db")));
        Assert.True(File.Exists(folder.PathOf("history.db")));
    }

    /// <summary>Each database gets its own migrations and none of the other's tables.</summary>
    [Fact]
    public async Task HistoryDb_HoldsTheStatistics_AndPorterDbDoesNot()
    {
        using ConfigFolder folder = new();
        DataStore data = await DataStore.OpenAsync(folder.Path, CancellationToken);
        const string Tables = "SELECT name FROM sqlite_schema WHERE type = 'table' ORDER BY name";

        await using SqliteConnection history = await data.History.OpenConnectionAsync(CancellationToken);
        string[] historyTables = await QueryNamesAsync(history, Tables);
        Assert.Contains("stat_periods", historyTables);
        Assert.DoesNotContain("devices", historyTables);
        Assert.Equal(
            ["0001_CreateStatistics.sql"],
            (await QueryNamesAsync(history, "SELECT scriptname FROM schemaversions ORDER BY scriptname"))[..1]
        );

        await using SqliteConnection porter = await data.Porter.OpenConnectionAsync(CancellationToken);
        Assert.DoesNotContain("stat_periods", await QueryNamesAsync(porter, Tables));
    }

    [Fact]
    public async Task ADeviceDeleted_TakesItsAddressesWithIt()
    {
        using ConfigFolder folder = new();
        DataStore data = await DataStore.OpenAsync(folder.Path, CancellationToken);
        await using SqliteConnection connection = await data.Porter.OpenConnectionAsync(CancellationToken);
        await ScalarAsync(
            connection,
            """
            INSERT INTO devices (id, first_seen_at, last_seen_at) VALUES ('a', 0, 0);
            INSERT INTO device_addresses (device_id, position, address) VALUES ('a', 0, X'C0A80114');
            DELETE FROM devices WHERE id = 'a';
            """
        );

        Assert.Equal(0L, await ScalarAsync(connection, "SELECT count(*) FROM device_addresses"));
        await Assert.ThrowsAsync<SqliteException>(
            () => ScalarAsync(
                connection,
                "INSERT INTO device_addresses (device_id, position, address) VALUES ('none', 0, X'C0A80114')"
            )
        );
    }

    [Fact]
    public async Task OpeningAgain_AppliesEachMigrationOnce()
    {
        using ConfigFolder folder = new();
        await DataStore.OpenAsync(folder.Path, CancellationToken);
        DataStore data = await DataStore.OpenAsync(folder.Path, CancellationToken);

        await using SqliteConnection connection = await data.Porter.OpenConnectionAsync(CancellationToken);
        string[] applied = await QueryNamesAsync(connection, "SELECT scriptname FROM schemaversions");
        Assert.Contains("0001_CreateDevices.sql", applied);
        Assert.Equal(applied.Distinct(StringComparer.Ordinal).Count(), applied.Length);
        Assert.Equal((long)applied.Length, await ScalarAsync(connection, "PRAGMA user_version"));
    }

    [Fact]
    public async Task AFailedMigration_Throws_NamingTheDatabaseTheScriptAndTheReason_AndAppliesNothing()
    {
        using ConfigFolder folder = new();
        await MakeConflictingTableAsync(folder);

        DatabaseMigrationException ex = await Assert.ThrowsAsync<DatabaseMigrationException>(
            () => DataStore.OpenAsync(folder.Path, CancellationToken)
        );

        Assert.StartsWith("porter.db: ", ex.Message, StringComparison.Ordinal);
        Assert.Contains("0001_CreateDevices.sql", ex.Message, StringComparison.Ordinal);
        Assert.Contains("table devices already exists", ex.Message, StringComparison.Ordinal);

        await using SqliteConnection connection = await OpenAsync(folder);
        Assert.Equal(
            ["devices"],
            await QueryNamesAsync(connection, "SELECT name FROM sqlite_schema WHERE type = 'table' ORDER BY name")
        );
    }

    [Fact]
    public async Task AFailedMigration_StopsTheServerFromStarting_WithTheErrorInTheLog()
    {
        using ConfigFolder folder = new();
        await WebServiceHarness.WriteConfigAsync(folder, LoopbackPorts.Free(), LoopbackPorts.Free(), null);
        await MakeConflictingTableAsync(folder);

        string log;
        await using (DnsWebService webService = new(false, folder.Path)
                     {
                         ArpSource = new FakeArpSource(),
                         VendorRegistryHttpHandler = FakeIeee.Unreachable,
                         DhcpNetwork = new FakeDhcpNetwork(),
                     })
        {
            LogManager serverLog = ((IApiHost)webService).Log;
            serverLog.LoggingType = LoggingType.File;
            log = serverLog.LogFolderAbsolutePath;

            await Assert.ThrowsAsync<DatabaseMigrationException>(() => webService.StartAsync(throwIfBindFails: true));
        }

        string text = string.Concat(Directory.GetFiles(log, "*.log").Select(File.ReadAllText));
        Assert.Contains("Failed to start DNS Server", text, StringComparison.Ordinal);
        Assert.Contains("porter.db: ", text, StringComparison.Ordinal);
        Assert.Contains("0001_CreateDevices.sql", text, StringComparison.Ordinal);
        Assert.Contains("table devices already exists", text, StringComparison.Ordinal);
    }

    /// <summary>
    /// A porter.db holding only a devices table the first migration can't create over, as a damaged or foreign one
    /// has. The config folder's own porter.db, which holds its admin, is replaced.
    /// </summary>
    private static async Task MakeConflictingTableAsync(ConfigFolder folder)
    {
        foreach (string file in Directory.GetFiles(folder.Path, "porter.db*"))
            File.Delete(file);

        await using SqliteConnection connection = await OpenAsync(folder);
        await ScalarAsync(connection, "CREATE TABLE devices (id TEXT PRIMARY KEY) STRICT");
    }

    private static Task<SqliteConnection> OpenAsync(ConfigFolder folder) =>
        new SqliteDataSource("Data Source=" + folder.PathOf("porter.db") + ";Pooling=False")
            .OpenConnectionAsync(CancellationToken);

    private static async Task<object?> ScalarAsync(SqliteConnection connection, string sql)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = sql;
        return await command.ExecuteScalarAsync(CancellationToken);
    }

    private static async Task<string[]> QueryNamesAsync(SqliteConnection connection, string sql)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = sql;
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(CancellationToken);

        List<string> names = [];
        while (await reader.ReadAsync(CancellationToken))
            names.Add(reader.GetString(0));

        return [.. names];
    }
}
