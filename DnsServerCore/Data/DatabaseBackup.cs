#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using JMW.Database.Sqlite.Abstractions;
using Microsoft.Data.Sqlite;

namespace DnsServerCore.Data;

/// <summary>
/// A backup zip of porter.db, history.db, and the apps folder, and a restore from one. A restore never touches a
/// file the running server has open: it checks the upload and stages it in a folder beside the live files, and the
/// next start swaps the staged files in before anything opens them.
/// </summary>
/// <remarks>
/// These commands aren't typed ones. <c>VACUUM INTO</c> can't run inside the transaction the generated validators
/// use, and the checks run against an uploaded file whose schema is what is in question.
/// </remarks>
internal static class DatabaseBackup
{
    /// <summary>The folder in the config folder that holds a checked restore until the next start.</summary>
    public const string StagedFolder = "restore-staged";

    /// <summary>What a replaced file or folder is renamed with, so the restore before last can be put back by hand.
    /// </summary>
    public const string ReplacedSuffix = ".before-restore";

    public const string AppsFolder = "apps";

    private const string IncomingFolder = "restore-incoming";
    private const string CopyPrefix = "backup-copy-";

    private static readonly DatabaseName[] Databases = [DatabaseName.Porter, DatabaseName.History];

    /// <summary>
    /// Writes the zip: each database as one consistent copy, taken while the server keeps running, and every file
    /// under the apps folder.
    /// </summary>
    public static async Task WriteAsync(
        DataStore data,
        string configFolder,
        Stream zip,
        bool porter,
        bool history,
        bool apps,
        CancellationToken cancellationToken
    )
    {
        using ZipArchive archive = new(zip, ZipArchiveMode.Create, leaveOpen: true, Encoding.UTF8);

        if (porter)
            await AddDatabaseAsync(archive, data.Porter, DatabaseName.Porter, configFolder, cancellationToken);

        if (history)
            await AddDatabaseAsync(archive, data.History, DatabaseName.History, configFolder, cancellationToken);

        if (apps)
            await AddAppsAsync(archive, Path.Combine(configFolder, AppsFolder), cancellationToken);
    }

    /// <summary>
    /// Unpacks the parts asked for, checks each database, and stages them for the next start, replacing any restore
    /// already staged.
    /// </summary>
    /// <exception cref="InvalidDataException">
    /// A database in the zip is damaged, isn't Porter's, or was made by a newer Porter. Nothing was staged, and the
    /// message is fit to show the caller.
    /// </exception>
    public static async Task StageAsync(
        DataStore live,
        string configFolder,
        ZipArchive archive,
        bool porter,
        bool history,
        bool apps,
        CancellationToken cancellationToken
    )
    {
        string incoming = Path.Combine(configFolder, IncomingFolder);
        DeleteFolder(incoming);
        Directory.CreateDirectory(incoming);

        try
        {
            if (porter)
                await StageDatabaseAsync(archive, incoming, DatabaseName.Porter, live.Porter, cancellationToken);

            if (history)
                await StageDatabaseAsync(archive, incoming, DatabaseName.History, live.History, cancellationToken);

            if (apps)
                await StageAppsAsync(archive, Path.Combine(incoming, AppsFolder), cancellationToken);

            // The rename is what stages it: a start never sees a restore that is only part unpacked.
            string staged = Path.Combine(configFolder, StagedFolder);
            DeleteFolder(staged);
            Directory.Move(incoming, staged);
        }
        catch
        {
            DeleteFolder(incoming);
            throw;
        }
    }

    /// <summary>
    /// Swaps a staged restore in. Call it at start, before either database is opened. Each replaced file or folder
    /// is kept beside the new one under <see cref="ReplacedSuffix"/>, written over by the next restore.
    /// </summary>
    /// <returns>What was put in place: porter.db, history.db, apps.</returns>
    /// <exception cref="IOException">
    /// A file couldn't be moved. The start must fail: the next one carries on from where this one stopped, since a
    /// staged file is moved in whether or not the live one is still there.
    /// </exception>
    public static List<string> ApplyStaged(string configFolder)
    {
        DeleteFolder(Path.Combine(configFolder, IncomingFolder));
        foreach (string copy in Directory.GetFiles(configFolder, CopyPrefix + "*"))
            File.Delete(copy);

        List<string> applied = [];
        string staged = Path.Combine(configFolder, StagedFolder);
        if (!Directory.Exists(staged))
            return applied;

        foreach (DatabaseName database in Databases)
        {
            string name = DataStore.FileName(database);
            string source = Path.Combine(staged, name);
            if (!File.Exists(source))
                continue;

            string live = Path.Combine(configFolder, name);
            if (File.Exists(live))
            {
                // The write-ahead log goes with its database. One is there only after a crash, since a clean stop
                // writes it into the database and removes it.
                foreach (string part in (string[])["-wal", "-shm", ""])
                {
                    File.Delete(live + ReplacedSuffix + part);
                    if (File.Exists(live + part))
                        File.Move(live + part, live + ReplacedSuffix + part);
                }
            }

            // A log left beside the new file would be replayed into it.
            File.Delete(live + "-wal");
            File.Delete(live + "-shm");
            File.Move(source, live);
            applied.Add(name);
        }

        string stagedApps = Path.Combine(staged, AppsFolder);
        if (Directory.Exists(stagedApps))
        {
            string liveApps = Path.Combine(configFolder, AppsFolder);
            if (Directory.Exists(liveApps))
            {
                DeleteFolder(liveApps + ReplacedSuffix);
                Directory.Move(liveApps, liveApps + ReplacedSuffix);
            }

            Directory.Move(stagedApps, liveApps);
            applied.Add(AppsFolder);
        }

        DeleteFolder(staged);
        return applied;
    }

    private static async Task AddDatabaseAsync(
        ZipArchive archive,
        SqliteDataSource database,
        DatabaseName name,
        string configFolder,
        CancellationToken cancellationToken
    )
    {
        // Beside the database, not in the temp folder: the copy holds what porter.db holds, and the config folder
        // is where that is already kept.
        string copy = Path.Combine(configFolder, CopyPrefix + Guid.NewGuid().ToString("N") + ".db");
        try
        {
            await using (SqliteConnection connection = await database.OpenConnectionAsync(cancellationToken))
            await using (SqliteCommand command = connection.CreateCommand())
            {
                command.CommandText = "VACUUM INTO $path";
                command.Parameters.AddWithValue("$path", copy);
                await command.ExecuteNonQueryAsync(cancellationToken);
            }

            await using FileStream source = new(copy, FileMode.Open, FileAccess.Read, FileShare.Read);
            await using Stream entry = archive.CreateEntry(DataStore.FileName(name)).Open();
            await source.CopyToAsync(entry, cancellationToken);
        }
        finally
        {
            File.Delete(copy);
        }
    }

    private static async Task AddAppsAsync(ZipArchive archive, string folder, CancellationToken cancellationToken)
    {
        if (!Directory.Exists(folder))
            return;

        foreach (string file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
        {
            string relative = Path.GetRelativePath(folder, file).Replace(Path.DirectorySeparatorChar, '/');
            await using FileStream source = new(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            await using Stream entry = archive.CreateEntry(AppsFolder + "/" + relative).Open();
            await source.CopyToAsync(entry, cancellationToken);
        }
    }

    private static async Task StageDatabaseAsync(
        ZipArchive archive,
        string incoming,
        DatabaseName database,
        SqliteDataSource live,
        CancellationToken cancellationToken
    )
    {
        string name = DataStore.FileName(database);
        ZipArchiveEntry entry = archive.GetEntry(name)
            ?? throw new InvalidDataException("The backup holds no " + name + ".");

        string path = Path.Combine(incoming, name);
        await using (Stream source = entry.Open())
        await using (FileStream target = new(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            await source.CopyToAsync(target, cancellationToken);

        long liveMigrations;
        await using (SqliteConnection connection = await live.OpenConnectionAsync(cancellationToken))
            liveMigrations = await MigrationCountAsync(connection, cancellationToken);

        try
        {
            await CheckAsync(path, database, liveMigrations, cancellationToken);
        }
        catch (SqliteException ex)
        {
            throw new InvalidDataException("The backup's " + name + " isn't a database Porter wrote.", ex);
        }

        // Opening a file made in write-ahead mode leaves these beside it, and they must not be staged.
        File.Delete(path + "-wal");
        File.Delete(path + "-shm");
    }

    private static async Task CheckAsync(
        string path,
        DatabaseName database,
        long liveMigrations,
        CancellationToken cancellationToken
    )
    {
        string name = DataStore.FileName(database);
        SqliteConnectionStringBuilder connectionString = new()
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWrite,
            Pooling = false,
        };

        await using SqliteConnection connection = new(connectionString.ToString());
        await connection.OpenAsync(cancellationToken);

        if (await ScalarAsync(connection, "PRAGMA quick_check(1)", null, cancellationToken) is not "ok")
            throw new InvalidDataException("The backup's " + name + " is damaged.");

        // The migrations table, and a table only this database has, so history.db can't be restored as porter.db.
        string marker = database == DatabaseName.Porter ? "devices" : "stat_periods";
        object? tables = await ScalarAsync(
            connection,
            "SELECT count(*) FROM sqlite_master WHERE type = 'table' AND name IN ('schemaversions', $marker)",
            marker,
            cancellationToken
        );
        if (tables is not 2L)
            throw new InvalidDataException("The backup's " + name + " isn't a " + name + " Porter wrote.");

        if (await MigrationCountAsync(connection, cancellationToken) > liveMigrations)
        {
            throw new InvalidDataException(
                "The backup's " + name + " was made by a newer Porter than this one. Update Porter, then restore it."
            );
        }
    }

    /// <summary>
    /// How many migrations a database has had. An older backup has fewer than the running server's, and the start
    /// that swaps it in applies the rest.
    /// </summary>
    private static async Task<long> MigrationCountAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken
    ) =>
        await ScalarAsync(connection, "SELECT count(*) FROM schemaversions", null, cancellationToken) is long count
            ? count
            : 0;

    private static async Task<object?> ScalarAsync(
        SqliteConnection connection,
        string sql,
        string? marker,
        CancellationToken cancellationToken
    )
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = sql;
        if (marker is not null)
            command.Parameters.AddWithValue("$marker", marker);

        return await command.ExecuteScalarAsync(cancellationToken);
    }

    private static async Task StageAppsAsync(ZipArchive archive, string folder, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(folder);
        string root = Path.GetFullPath(folder) + Path.DirectorySeparatorChar;

        foreach (ZipArchiveEntry entry in archive.Entries)
        {
            if (!entry.FullName.StartsWith(AppsFolder + "/", StringComparison.Ordinal) || (entry.Name.Length == 0))
                continue;

            string path = Path.GetFullPath(Path.Combine(folder, entry.FullName[(AppsFolder.Length + 1)..]));
            if (!path.StartsWith(root, StringComparison.Ordinal))
                throw new InvalidDataException("The backup holds a path outside the apps folder: " + entry.FullName);

            Directory.CreateDirectory(Path.GetDirectoryName(path) ?? folder);
            await using Stream source = entry.Open();
            await using FileStream target = new(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            await source.CopyToAsync(target, cancellationToken);
        }
    }

    private static void DeleteFolder(string folder)
    {
        if (Directory.Exists(folder))
            Directory.Delete(folder, recursive: true);
    }
}
