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

/// <summary>
/// Opening the databases: the connection settings, migrations applied once, a porter.db migration that fails the
/// start, and a history.db that fails and is moved aside.
/// </summary>
public sealed class DataStoreTests
{
    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    [Fact]
    public async Task EveryConnection_UsesWal_ForeignKeys_ABusyTimeout_AndNormalSync()
    {
        using ConfigFolder folder = new();
        using DataStore data = await DataStore.OpenAsync(folder.Path, CancellationToken);

        foreach (Database database in (Database[])[data.Porter, data.Porter, data.History])
        {
            object?[] settings = await database.RunAsync(
                static async (c, _) =>
                    (object?[])[
                        await ScalarAsync(c, "PRAGMA journal_mode"),
                        await ScalarAsync(c, "PRAGMA foreign_keys"),
                        await ScalarAsync(c, "PRAGMA busy_timeout"),
                        await ScalarAsync(c, "PRAGMA synchronous"),
                    ],
                CancellationToken
            );
            Assert.Equal(["wal", 1L, 5000L, 1L], settings);
        }

        Assert.True(File.Exists(folder.PathOf("porter.db")));
        Assert.True(File.Exists(folder.PathOf("history.db")));
    }

    /// <summary>Each database gets its own migrations and none of the other's tables.</summary>
    [Fact]
    public async Task HistoryDb_HoldsTheStatistics_AndPorterDbDoesNot()
    {
        using ConfigFolder folder = new();
        using DataStore data = await DataStore.OpenAsync(folder.Path, CancellationToken);
        const string Tables = "SELECT name FROM sqlite_schema WHERE type = 'table' ORDER BY name";

        string[] historyTables = await data.History.RunAsync((c, _) => QueryNamesAsync(c, Tables), CancellationToken);
        Assert.Contains("stat_buckets", historyTables);
        Assert.DoesNotContain("devices", historyTables);
        string[] historyScripts = await data.History.RunAsync(
            static (c, _) => QueryNamesAsync(c, "SELECT scriptname FROM schemaversions ORDER BY scriptname"),
            CancellationToken
        );
        Assert.Equal(["0001_CreateStatistics.sql"], historyScripts[..1]);

        string[] porterTables = await data.Porter.RunAsync((c, _) => QueryNamesAsync(c, Tables), CancellationToken);
        Assert.DoesNotContain("stat_buckets", porterTables);
    }

    [Fact]
    public async Task ADeviceDeleted_TakesItsAddressesWithIt()
    {
        using ConfigFolder folder = new();
        using DataStore data = await DataStore.OpenAsync(folder.Path, CancellationToken);
        object? left = await data.Porter.RunAsync(
            static async (c, _) =>
            {
                await ScalarAsync(
                    c,
                    """
                    INSERT INTO devices (id, first_seen_at, last_seen_at) VALUES ('a', 0, 0);
                    INSERT INTO device_addresses (device_id, position, address) VALUES ('a', 0, X'C0A80114');
                    DELETE FROM devices WHERE id = 'a';
                    """
                );
                return await ScalarAsync(c, "SELECT count(*) FROM device_addresses");
            },
            CancellationToken
        );

        Assert.Equal(0L, left);
        await Assert.ThrowsAsync<SqliteException>(
            () => data.Porter.RunAsync(
                static (c, _) => ScalarAsync(
                    c,
                    "INSERT INTO device_addresses (device_id, position, address) VALUES ('none', 0, X'C0A80114')"
                ),
                CancellationToken
            )
        );
    }

    [Fact]
    public async Task OpeningAgain_AppliesEachMigrationOnce()
    {
        using ConfigFolder folder = new();
        (await DataStore.OpenAsync(folder.Path, CancellationToken)).Dispose();
        using DataStore data = await DataStore.OpenAsync(folder.Path, CancellationToken);

        (string[] applied, object? version) = await data.Porter.RunAsync(
            static async (c, _) => (
                await QueryNamesAsync(c, "SELECT scriptname FROM schemaversions"),
                await ScalarAsync(c, "PRAGMA user_version")
            ),
            CancellationToken
        );
        Assert.Contains("0001_CreateDevices.sql", applied);
        Assert.Equal(applied.Distinct(StringComparer.Ordinal).Count(), applied.Length);
        Assert.Equal((long)applied.Length, version);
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
        await using (DnsWebService webService = NewService(folder))
        {
            LogManager serverLog = ((IApiHost)webService).Log;
            serverLog.LoggingType = LoggingType.File;
            log = serverLog.LogFolderAbsolutePath;

            await Assert.ThrowsAsync<DatabaseMigrationException>(() => webService.StartAsync(throwIfBindFails: true));
        }

        string text = LogText(log);
        Assert.Contains("Failed to start PorterDNS", text, StringComparison.Ordinal);
        Assert.Contains("porter.db: ", text, StringComparison.Ordinal);
        Assert.Contains("0001_CreateDevices.sql", text, StringComparison.Ordinal);
        Assert.Contains("table devices already exists", text, StringComparison.Ordinal);
        Assert.Empty(Directory.GetFiles(folder.Path, "history.db" + DataStore.FailedSuffix + "*"));
    }

    public static TheoryData<string> DamagedHistories => ["not a database", "a table a migration can't create"];

    /// <summary>history.db holds only what can be lost, so one that won't open is set aside rather than stop DNS.</summary>
    [Theory]
    [MemberData(nameof(DamagedHistories))]
    public async Task AHistoryDbThatFailsToOpen_IsMovedAside_AndAFreshOneOpens(string damage)
    {
        using ConfigFolder folder = new();
        byte[] damaged = await DamageHistoryAsync(folder, damage);

        using DataStore data = await DataStore.OpenAsync(folder.Path, CancellationToken);

        HistoryReset reset = data.HistoryReset ?? throw new InvalidOperationException("history.db wasn't moved.");
        Assert.StartsWith(folder.PathOf("history.db" + DataStore.FailedSuffix), reset.MovedTo, StringComparison.Ordinal);

        // The failed migration switched the file to WAL, so only its tables, not its bytes, are as they were.
        if (damage == "a table a migration can't create")
        {
            Assert.Equal(["queries"], await TableNamesAsync(reset.MovedTo));
        }
        else
        {
            Assert.Equal(damaged, await File.ReadAllBytesAsync(reset.MovedTo, CancellationToken));
        }

        string[] columns = await data.History.RunAsync(
            static (c, _) => QueryNamesAsync(c, "SELECT name FROM pragma_table_info('queries')"),
            CancellationToken
        );
        Assert.Contains("name", columns);
        Assert.DoesNotContain("not_ours", columns);
    }

    private static async Task<string[]> TableNamesAsync(string path)
    {
        await using SqliteConnection connection = await new SqliteDataSource(
            "Data Source=" + path + ";Mode=ReadOnly;Pooling=False"
        ).OpenConnectionAsync(CancellationToken);
        return await QueryNamesAsync(connection, "SELECT name FROM sqlite_schema WHERE type = 'table' ORDER BY name");
    }

    /// <summary>A log left by a crash goes with its database, and replaces one already at the new name.</summary>
    [Theory]
    [InlineData(new[] { "" }, new[] { "" })]
    [InlineData(new[] { "", "-wal", "-shm" }, new[] { "", "-wal", "-shm" })]
    [InlineData(new[] { "" }, new[] { "-wal" })]
    public void Move_TakesTheLogWithTheDatabase_ReplacingWhatWasThere(string[] live, string[] alreadyThere)
    {
        using ConfigFolder folder = new();
        string from = folder.PathOf("a.db");
        string to = folder.PathOf("a.db.aside");
        foreach (string part in live)
            File.WriteAllText(from + part, "live" + part);

        foreach (string part in alreadyThere)
            File.WriteAllText(to + part, "old" + part);

        DataStore.Move(from, to);

        foreach (string part in (string[])["", "-wal", "-shm"])
        {
            Assert.False(File.Exists(from + part));
            Assert.Equal(
                live.Contains(part) ? "live" + part : null,
                File.Exists(to + part) ? File.ReadAllText(to + part) : null
            );
        }
    }

    [Fact]
    public async Task AHistoryDbThatOpensClean_LeavesNothingMoved()
    {
        using ConfigFolder folder = new();
        (await DataStore.OpenAsync(folder.Path, CancellationToken)).Dispose();

        using DataStore data = await DataStore.OpenAsync(folder.Path, CancellationToken);

        Assert.Null(data.HistoryReset);
        Assert.Empty(Directory.GetFiles(folder.Path, "history.db" + DataStore.FailedSuffix + "*"));
    }

    /// <summary>
    /// A history.db that fails to open, or opens but fails once history starts on it, such as with a table gone,
    /// doesn't stop DNS.
    /// </summary>
    [Theory]
    [MemberData(nameof(DamagedHistoryStarts))]
    public async Task AServerWhoseHistoryDbFails_StartsDnsAnyway_OnAFreshOne_AndSaysSoInTheLog(string damage)
    {
        using ConfigFolder folder = new();
        await WebServiceHarness.WriteConfigAsync(folder, LoopbackPorts.Free(), LoopbackPorts.Free(), null);

        // The folder's log.config turns logging off. Its fourth byte is the logging type, and 1 logs to files.
        byte[] logConfig = await File.ReadAllBytesAsync(folder.PathOf("log.config"), CancellationToken);
        logConfig[3] = (byte)LoggingType.File;
        await File.WriteAllBytesAsync(folder.PathOf("log.config"), logConfig, CancellationToken);

        if (damage == "a table gone")
        {
            await RunOnHistoryAsync(folder, "DROP TABLE queries");
        }
        else
        {
            await DamageHistoryAsync(folder, damage);
        }

        string log;
        await using (DnsWebService webService = NewService(folder))
        {
            await webService.StartAsync(throwIfBindFails: true);
            log = ((IApiHost)webService).Log.LogFolderAbsolutePath;

            // Writes to the fresh file.
            await ((IApiHost)webService).History.FlushAsync(CancellationToken);
        }

        string moved = Assert.Single(Directory.GetFiles(folder.Path, "history.db" + DataStore.FailedSuffix + "*"));
        string text = LogText(log);
        int logged = text.IndexOf("history.db failed, so it was moved to '", StringComparison.Ordinal);
        Assert.True(logged >= 0, text);
        Assert.Contains(Path.GetFileName(moved) + "'", text[logged..], StringComparison.Ordinal);
        Assert.Contains("was started successfully", text, StringComparison.Ordinal);
    }

    public static TheoryData<string> DamagedHistoryStarts => ["not a database", "a table gone"];

    private static DnsWebService NewService(ConfigFolder folder) =>
        new(false, folder.Path)
        {
            ArpSource = new FakeArpSource(),
            VendorRegistryHttpHandler = FakeIeee.Unreachable,
            DhcpNetwork = new FakeDhcpNetwork(),
            LokiHttpHandler = static () => new History.FakeLoki(),
        };

    private static string LogText(string folder) =>
        string.Concat(Directory.GetFiles(folder, "*.log").Order(StringComparer.Ordinal).Select(File.ReadAllText));

    /// <summary>Replaces the folder's history.db with a damaged one.</summary>
    /// <returns>The damaged file's bytes.</returns>
    private static async Task<byte[]> DamageHistoryAsync(ConfigFolder folder, string damage)
    {
        foreach (string file in Directory.GetFiles(folder.Path, "history.db*"))
            File.Delete(file);

        switch (damage)
        {
            case "not a database":
                await File.WriteAllTextAsync(folder.PathOf("history.db"), new string('x', 4096), CancellationToken);
                break;

            case "a table a migration can't create":
                await RunOnHistoryAsync(folder, "CREATE TABLE queries (not_ours INTEGER) STRICT");
                break;

            default:
                throw new ArgumentOutOfRangeException(nameof(damage), damage, null);
        }

        return await File.ReadAllBytesAsync(folder.PathOf("history.db"), CancellationToken);
    }

    private static async Task RunOnHistoryAsync(ConfigFolder folder, string sql)
    {
        await using SqliteConnection connection = await new SqliteDataSource(
            "Data Source=" + folder.PathOf("history.db") + ";Pooling=False"
        ).OpenConnectionAsync(CancellationToken);
        await ScalarAsync(connection, sql);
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
