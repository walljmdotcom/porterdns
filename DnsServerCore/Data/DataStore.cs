#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using JMW.Database.Sqlite.Abstractions;
using JMW.Migrations.Sqlite;
using Microsoft.Data.Sqlite;

namespace DnsServerCore.Data;

/// <summary>The SQLite databases in the config folder.</summary>
internal enum DatabaseName
{
    /// <summary>porter.db: everything the server keeps.</summary>
    Porter,

    /// <summary>history.db: the query log and statistics, which can grow or be wiped apart from porter.db.</summary>
    History,
}

/// <summary>Names the database the <see cref="DatabaseCommandAttribute"/> methods of a class run against.</summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
internal sealed class CommandDatabaseAttribute : Attribute
{
    public CommandDatabaseAttribute(DatabaseName database)
    {
        Database = database;
    }

    public DatabaseName Database { get; }
}

/// <summary>What a command that returns no rows yields.</summary>
internal sealed record NoRows;

internal static class CommandExtensions
{
    /// <summary>Runs a command that returns no rows.</summary>
    public static async Task ExecuteAsync(this IAsyncEnumerable<NoRows> command, CancellationToken cancellationToken)
    {
        await foreach (NoRows _ in command.WithCancellation(cancellationToken))
        {
        }
    }
}

/// <summary>Rows grouped by the id of the row that owns them, such as a zone's records by zone.</summary>
internal static class RowGroups
{
    public static Dictionary<long, List<T>> By<T>(List<T> rows, Func<T, long> ownerId)
    {
        Dictionary<long, List<T>> byOwner = [];
        foreach (T row in rows)
        {
            long id = ownerId(row);
            if (!byOwner.TryGetValue(id, out List<T>? list))
            {
                list = [];
                byOwner.Add(id, list);
            }

            list.Add(row);
        }

        return byOwner;
    }

    /// <summary>Reads every row of a command to a list first, then groups them.</summary>
    public static async Task<Dictionary<long, List<T>>> ReadAsync<T>(
        IAsyncEnumerable<T> command,
        Func<T, long> ownerId,
        CancellationToken cancellationToken
    ) =>
        By(await command.ToListAsync(cancellationToken), ownerId);

    /// <summary>The owner's rows, or none.</summary>
    public static List<T> Of<T>(Dictionary<long, List<T>> groups, long ownerId) =>
        groups.TryGetValue(ownerId, out List<T>? list) ? list : [];
}

/// <summary>Turns the server's UTC times into the <see cref="DateTimeOffset"/> the databases store.</summary>
internal static class StoredTime
{
    /// <param name="utc">A UTC time. One of unspecified kind is taken as UTC.</param>
    public static DateTimeOffset From(DateTime utc) =>
        new(utc.Kind == DateTimeKind.Local ? utc.ToUniversalTime() : DateTime.SpecifyKind(utc, DateTimeKind.Utc));

    public static DateTimeOffset? From(DateTime? utc) => utc is DateTime at ? From(at) : null;
}

/// <summary>A history.db that couldn't be opened or started, moved aside for a fresh one.</summary>
/// <param name="MovedTo">The damaged file's new path. Its write-ahead log, if it had one, is beside it.</param>
/// <param name="Cause">What failed.</param>
internal sealed record HistoryReset(string MovedTo, Exception Cause);

/// <summary>porter.db and history.db in the config folder, opened and migrated.</summary>
/// <remarks>
/// porter.db holds the zones, blocking, and settings, so a failure to open it fails the start. history.db holds only
/// the query log and statistics, so one that fails is moved aside for a fresh one and DNS starts anyway.
/// </remarks>
internal sealed class DataStore : IDisposable
{
    /// <summary>What a history.db that failed is renamed with, followed by the UTC time it was moved.</summary>
    public const string FailedSuffix = ".failed-";

    private readonly string _configFolder;

    private DataStore(string configFolder, Database porter, Database history, HistoryReset? historyReset)
    {
        _configFolder = configFolder;
        Porter = porter;
        History = history;
        HistoryReset = historyReset;
    }

    public Database Porter { get; }

    public Database History { get; private set; }

    /// <summary>The history.db moved aside since the store opened, or null when none was.</summary>
    public HistoryReset? HistoryReset { get; private set; }

    public static string FileName(DatabaseName database) =>
        database switch
        {
            DatabaseName.Porter => "porter.db",
            DatabaseName.History => "history.db",
            _ => throw new ArgumentOutOfRangeException(nameof(database), database, null),
        };

    /// <summary>
    /// Opens the databases in <paramref name="configFolder"/>, making them when they're missing, and applies their
    /// pending migrations. A history.db that fails to open or migrate is moved aside and a fresh one made, which
    /// <see cref="HistoryReset"/> then names.
    /// </summary>
    /// <exception cref="DatabaseMigrationException">
    /// A porter.db migration failed. Each run is one transaction, so the database is as it was before.
    /// </exception>
    public static async Task<DataStore> OpenAsync(string configFolder, CancellationToken cancellationToken)
    {
        Database porter = await OpenAsync(configFolder, DatabaseName.Porter, cancellationToken);
        try
        {
            Database history;
            HistoryReset? reset = null;
            try
            {
                history = await OpenAsync(configFolder, DatabaseName.History, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                reset = new HistoryReset(MoveHistoryAside(configFolder), ex);
                history = await OpenAsync(configFolder, DatabaseName.History, cancellationToken);
            }

            return new DataStore(configFolder, porter, history, reset);
        }
        catch
        {
            porter.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Moves a history.db that failed after it opened aside, and opens a fresh one in its place. Call it only while
    /// nothing else uses <see cref="History"/>.
    /// </summary>
    /// <param name="cause">What failed, for <see cref="HistoryReset"/>.</param>
    public async Task ReplaceHistoryAsync(Exception cause, CancellationToken cancellationToken)
    {
        History.Dispose();
        HistoryReset = new HistoryReset(MoveHistoryAside(_configFolder), cause);
        History = await OpenAsync(_configFolder, DatabaseName.History, cancellationToken);
    }

    /// <summary>
    /// Renames a database file and its write-ahead log, replacing any already at the new name. A clean stop leaves
    /// no log, so one is there only after a crash, and it must go with its database or SQLite replays it into the
    /// next file of the old name.
    /// </summary>
    public static void Move(string from, string to)
    {
        foreach (string part in (string[])["-wal", "-shm", ""])
        {
            File.Delete(to + part);
            if (File.Exists(from + part))
                File.Move(from + part, to + part);
        }
    }

    /// <summary>Stops each database's threads once the work already queued on them has run.</summary>
    public void Dispose()
    {
        Porter.Dispose();
        History.Dispose();
    }

    /// <summary>
    /// Makes each commit on the connection wait for the disk, so a change a request reported done survives a power
    /// cut as well as a crash. Connections open with synchronous NORMAL, whose last commits a power cut can undo.
    /// </summary>
    /// <remarks>
    /// Not a typed command: the generated validator runs each command inside a transaction, where SQLite refuses to
    /// change this setting.
    /// </remarks>
    public static async Task UseFullSyncAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "PRAGMA synchronous = FULL";
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>Applies the database's pending migrations to an open connection with no transaction.</summary>
    public static Task MigrateAsync(
        SqliteConnection connection,
        DatabaseName database,
        CancellationToken cancellationToken
    ) =>
        DatabaseMigrator.MigrateAsync(
            connection,
            typeof(DataStore).Assembly,
            database switch
            {
                DatabaseName.Porter => "Data/Migrations/Porter",
                DatabaseName.History => "Data/Migrations/History",
                _ => throw new ArgumentOutOfRangeException(nameof(database), database, null),
            },
            cancellationToken
        );

    /// <returns>The path history.db was moved to.</returns>
    private static string MoveHistoryAside(string configFolder)
    {
        string live = Path.Combine(configFolder, FileName(DatabaseName.History));
        string aside = live + FailedSuffix
            + DateTime.UtcNow.ToString("yyyyMMdd'T'HHmmssfff'Z'", CultureInfo.InvariantCulture);
        Move(live, aside);
        return aside;
    }

    private static async Task<Database> OpenAsync(
        string configFolder,
        DatabaseName database,
        CancellationToken cancellationToken
    )
    {
        // No pooling: nothing holds the files open between uses, so a stopped server leaves them closed and the
        // last connection to close checkpoints the WAL. Porter opens few connections, so pooling saves little.
        SqliteConnectionStringBuilder connectionString = new()
        {
            DataSource = Path.Combine(configFolder, FileName(database)),
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
        };

        Database opened = new(new SqliteDataSource(connectionString.ToString()), FileName(database));
        try
        {
            await opened.RunAsync((c, ct) => MigrateAsync(c, database, ct), cancellationToken);
            return opened;
        }
        catch (DatabaseMigrationException ex)
        {
            opened.Dispose();

            // The engine's message names the script and its inner exception says what failed; a log written without
            // stack traces shows only the outer message, so both go in it.
            throw new DatabaseMigrationException(
                FileName(database) + ": " + ex.Message + " " + ex.InnerException?.Message,
                ex
            );
        }
        catch
        {
            opened.Dispose();
            throw;
        }
    }
}
