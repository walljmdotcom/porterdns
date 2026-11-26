#nullable enable

using System;
using System.Collections.Generic;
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

/// <summary>porter.db and history.db in the config folder, opened and migrated.</summary>
internal sealed class DataStore : IDisposable
{
    private DataStore(Database porter, Database history)
    {
        Porter = porter;
        History = history;
    }

    public Database Porter { get; }

    public Database History { get; }

    public static string FileName(DatabaseName database) =>
        database switch
        {
            DatabaseName.Porter => "porter.db",
            DatabaseName.History => "history.db",
            _ => throw new ArgumentOutOfRangeException(nameof(database), database, null),
        };

    /// <summary>
    /// Opens the databases in <paramref name="configFolder"/>, making them when they're missing, and applies their
    /// pending migrations.
    /// </summary>
    /// <exception cref="DatabaseMigrationException">
    /// A migration failed. Each run is one transaction, so the database is as it was before.
    /// </exception>
    public static async Task<DataStore> OpenAsync(string configFolder, CancellationToken cancellationToken)
    {
        Database porter = await OpenAsync(configFolder, DatabaseName.Porter, cancellationToken);
        try
        {
            Database history = await OpenAsync(configFolder, DatabaseName.History, cancellationToken);
            return new DataStore(porter, history);
        }
        catch
        {
            porter.Dispose();
            throw;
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
