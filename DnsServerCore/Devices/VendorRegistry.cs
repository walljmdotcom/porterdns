#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using DnsServerCore.Data;
using JMW.Database.Sqlite.Abstractions;
using Microsoft.Data.Sqlite;

namespace DnsServerCore.Devices;

/// <summary>Makes the handler a registry download sends its requests through.</summary>
internal delegate HttpMessageHandler VendorHttpHandlerFactory();

/// <summary>A refresh finished. <paramref name="message"/> says how, in words for the web UI.</summary>
internal delegate void VendorRefreshedHandler(bool succeeded, string message);

/// <summary>What GET /vendor-registry reports.</summary>
/// <param name="Table">The rows in use, or null when neither the stored copy nor the snapshot could be read.</param>
internal sealed record VendorRegistryStatus(
    VendorTable? Table,
    DateTime? RefreshedAt,
    DateTime NextRefreshAt,
    int RefreshIntervalDays,
    string? LastError
);

/// <summary>What the registry keeps between restarts, in porter.db.</summary>
/// <param name="RefreshedAt">The last successful download, whether or not it changed anything.</param>
/// <param name="StoredAt">When the stored download was made, or null when none is stored.</param>
/// <param name="Failures">Downloads failed in a row since the last success, which sets the retry backoff.</param>
internal sealed record VendorRegistryState(
    int RefreshIntervalDays,
    DateTime? RefreshedAt,
    DateTime? StoredAt,
    string? LastError,
    int Failures,
    DateTime? LastFailureAt
);

/// <summary>
/// The IEEE registries Porter matches MAC addresses against. It starts from the snapshot that ships with the server,
/// or from its own last download when that is newer, and downloads the registries again every refresh interval or
/// when asked. A download replaces the table only once every file has been read and checked; on any failure the
/// table in use stays.
/// </summary>
internal sealed class VendorRegistry : IAsyncDisposable
{
    public const int DefaultRefreshIntervalDays = 30;
    public const int MinRefreshIntervalDays = 1;
    public const int MaxRefreshIntervalDays = 365;

    /// <summary>The most one registry file may hold, downloaded or decompressed. MA-L is about 4 MiB.</summary>
    public const int MaxFileBytes = 32 * 1024 * 1024;

    /// <summary>A download is refused when it has more than this share fewer rows than the table in use.</summary>
    public const double MaxShrink = 0.10;

    public static readonly TimeSpan FirstCheckDelay = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan DownloadTimeout = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan FirstRetryDelay = TimeSpan.FromHours(1);

    private const string SnapshotDateFileName = "snapshot.txt";

    // Timers can't wait longer than about 49 days, so a long wait is taken in steps.
    private static readonly TimeSpan MaxTimerStep = TimeSpan.FromDays(1);

    private static readonly VendorRegistryState DefaultState =
        new(DefaultRefreshIntervalDays, null, null, null, 0, null);

    private readonly SqliteDataSource _database;
    private readonly string _snapshotFolder;
    private readonly LogManager _log;
    private readonly VendorHttpHandlerFactory _createHandler;
    private readonly TimeProvider _time;
    private readonly DateTime _startedAt;
    private readonly DateTime? _snapshotAt;
    private readonly Lock _lock = new();
    private readonly SemaphoreSlim _saveGate = new(1, 1);
    private readonly CancellationTokenSource _stopping = new();

    private VendorRegistryState _state;
    private VendorTable? _table;
    private Task? _loading;
    private Task? _refreshing;
    private ITimer? _timer;

    private VendorRegistry(
        SqliteDataSource database,
        string snapshotFolder,
        LogManager log,
        VendorHttpHandlerFactory createHandler,
        TimeProvider time,
        VendorRegistryState state
    )
    {
        _database = database;
        _snapshotFolder = snapshotFolder;
        _log = log;
        _createHandler = createHandler;
        _time = time;
        _startedAt = time.GetUtcNow().UtcDateTime;
        _snapshotAt = ReadSnapshotDate(snapshotFolder);
        _state = state;
    }

    /// <summary>Raised after each refresh, scheduled or asked for.</summary>
    public event VendorRefreshedHandler? Refreshed;

    /// <summary>Reads the schedule saved in porter.db. The table itself is read on first use.</summary>
    /// <param name="snapshotFolder">The folder holding the snapshot that ships with the server.</param>
    public static async Task<VendorRegistry> OpenAsync(
        SqliteDataSource database,
        string snapshotFolder,
        LogManager log,
        VendorHttpHandlerFactory createHandler,
        TimeProvider time,
        CancellationToken cancellationToken
    )
    {
        VendorRegistryState state = await ReadStateAsync(database, log, cancellationToken);
        return new VendorRegistry(database, snapshotFolder, log, createHandler, time, state);
    }

    /// <summary>Arms the scheduled refresh.</summary>
    public void Start()
    {
        lock (_lock)
        {
            _timer ??= _time.CreateTimer(
                static state => (state as VendorRegistry)?.OnTimer(),
                this,
                Timeout.InfiniteTimeSpan,
                Timeout.InfiniteTimeSpan
            );

            Arm();
        }
    }

    /// <summary>The rows in use, read from disk on first use.</summary>
    public async Task<VendorTable?> GetTableAsync()
    {
        Task loading;
        lock (_lock)
            loading = _loading ??= Task.Run(LoadAsync);

        await loading;
        return Volatile.Read(ref _table);
    }

    public async Task<VendorRegistryStatus> GetStatusAsync()
    {
        VendorTable? table = await GetTableAsync();

        lock (_lock)
            return new VendorRegistryStatus(
                table,
                RefreshedAt(),
                NextRefreshAt(),
                _state.RefreshIntervalDays,
                _state.LastError
            );
    }

    public async Task SetRefreshIntervalAsync(int days, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(days, MinRefreshIntervalDays);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(days, MaxRefreshIntervalDays);

        lock (_lock)
        {
            _state = _state with { RefreshIntervalDays = days };
            Arm();
        }

        await SaveStateAsync(cancellationToken);
    }

    /// <summary>Downloads the registries now, or joins the download already running.</summary>
    public Task RefreshAsync()
    {
        lock (_lock)
        {
            if ((_refreshing is null) || _refreshing.IsCompleted)
                _refreshing = Task.Run(RunRefreshAsync);

            return _refreshing;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stopping.CancelAsync();

        Task? refreshing;
        Task? loading;
        lock (_lock)
        {
            _timer?.Dispose();
            _timer = null;
            refreshing = _refreshing;
            loading = _loading;
        }

        if (refreshing is not null)
            await refreshing;

        if (loading is not null)
        {
            try
            {
                await loading;
            }
            catch (OperationCanceledException)
            {
            }
        }
    }

    /// <summary>When the table in use was last downloaded, by the server or by the snapshot script.</summary>
    private DateTime? RefreshedAt()
    {
        if ((_state.RefreshedAt is DateTime refreshed)
            && ((_snapshotAt is not DateTime snapshot) || (refreshed >= snapshot)))
        {
            return refreshed;
        }

        return _snapshotAt;
    }

    /// <summary>
    /// The interval after the last download, or a backoff after a failure, but never in the first minutes.
    /// </summary>
    private DateTime NextRefreshAt()
    {
        TimeSpan interval = TimeSpan.FromDays(_state.RefreshIntervalDays);
        DateTime due;

        if ((_state.Failures > 0) && (_state.LastFailureAt is DateTime failedAt))
        {
            TimeSpan backoff = FirstRetryDelay * Math.Pow(2, Math.Min(_state.Failures - 1, 16));
            due = failedAt + (backoff < interval ? backoff : interval);
        }
        else
        {
            due = (RefreshedAt() ?? _startedAt) + interval;
        }

        DateTime earliest = _startedAt + FirstCheckDelay;
        return due < earliest ? earliest : due;
    }

    /// <summary>Sets the timer for the next refresh. Call it holding the lock.</summary>
    private void Arm()
    {
        TimeSpan wait = NextRefreshAt() - _time.GetUtcNow().UtcDateTime;

        if (wait < TimeSpan.Zero)
            wait = TimeSpan.Zero;
        else if (wait > MaxTimerStep)
            wait = MaxTimerStep;

        _timer?.Change(wait, Timeout.InfiniteTimeSpan);
    }

    private void OnTimer()
    {
        lock (_lock)
        {
            if (_time.GetUtcNow().UtcDateTime < NextRefreshAt())
            {
                Arm();
                return;
            }
        }

        _ = RefreshAsync();
    }

    private async Task LoadAsync()
    {
        VendorTable? table = null;
        DateTime? storedAt;
        lock (_lock)
            storedAt = _state.StoredAt;

        if ((storedAt is DateTime stored) && ((_snapshotAt is not DateTime snapshot) || (stored >= snapshot)))
        {
            (table, string? error) = await ReadStoredAsync(_stopping.Token);
            if (error is not null)
                _log.Write("The downloaded vendor registry couldn't be read, so the snapshot is used: " + error);
        }

        if (table is null)
        {
            (table, string? error) = await ReadFolderAsync(_snapshotFolder, _stopping.Token);
            if (error is not null)
                _log.Write("The bundled vendor registry snapshot couldn't be read: " + error);
        }

        Interlocked.CompareExchange(ref _table, table, null);
    }

    /// <summary>Never throws: every outcome ends in the log, the state, and a <see cref="Refreshed"/> call.</summary>
    private async Task RunRefreshAsync()
    {
        bool succeeded = false;
        string message;

        try
        {
            VendorTable? current = await GetTableAsync();
            (VendorTable? downloaded, IReadOnlyDictionary<VendorBlock, byte[]>? files, string? error) =
                await DownloadAsync(current);

            if ((downloaded is null) || (files is null))
            {
                error ??= "The download failed.";
                message = "The vendor registry download failed, and the registry in use is unchanged. " + error;
                RecordFailure(error);
            }
            else
            {
                bool changed = downloaded.Version != current?.Version;
                if (changed)
                    await StoreAsync(files);

                RecordSuccess(changed);
                Volatile.Write(ref _table, downloaded);
                succeeded = true;
                message = changed
                    ? "The vendor registry was updated, with "
                        + downloaded.Total.ToString("N0", CultureInfo.InvariantCulture) + " rows."
                    : "The vendor registry is already up to date.";
            }

            await SaveStateAsync(_stopping.Token);
        }
        catch (OperationCanceledException) when (_stopping.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            _log.Write("The vendor registry refresh failed.", ex);
            message = "The vendor registry refresh failed, and the registry in use is unchanged.";
            RecordFailure("The refresh failed. The server log has the details.");
        }

        _log.Write(message);
        Refreshed?.Invoke(succeeded, message);
    }

    private async Task<(VendorTable? Table, IReadOnlyDictionary<VendorBlock, byte[]>? Files, string? Error)>
        DownloadAsync(VendorTable? current)
    {
        using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(_stopping.Token);
        timeout.CancelAfter(DownloadTimeout);

        Dictionary<VendorBlock, byte[]> files = [];

        try
        {
            using HttpClient client = new(_createHandler(), disposeHandler: true)
            {
                Timeout = Timeout.InfiniteTimeSpan,
                MaxResponseContentBufferSize = MaxFileBytes,
            };

            foreach (VendorBlock block in Enum.GetValues<VendorBlock>())
            {
                (byte[]? file, string? error) = await DownloadFileAsync(client, block, timeout.Token);
                if (file is null)
                    return (null, null, error);

                files[block] = file;
            }
        }
        catch (OperationCanceledException) when (!_stopping.IsCancellationRequested)
        {
            return (null, null, "IEEE didn't send the registries within " + DownloadTimeout.TotalMinutes + " minutes.");
        }
        catch (HttpRequestException ex)
        {
            _log.Write("The vendor registry download couldn't reach IEEE.", ex);
            return (null, null, "Porter couldn't reach IEEE.");
        }
        catch (IOException ex)
        {
            _log.Write("The vendor registry download broke off.", ex);
            return (null, null, "The download broke off.");
        }

        if (!VendorTable.TryParse(files, out VendorTable? table, out string? parseError))
            return (null, null, parseError);

        if ((current is not null) && (table.Total < current.Total * (1 - MaxShrink)))
        {
            return (
                null,
                null,
                "The download has " + table.Total.ToString("N0", CultureInfo.InvariantCulture)
                    + " rows, more than 10% fewer than the "
                    + current.Total.ToString("N0", CultureInfo.InvariantCulture) + " in use."
            );
        }

        return (table, files, null);
    }

    private static async Task<(byte[]? File, string? Error)> DownloadFileAsync(
        HttpClient client,
        VendorBlock block,
        CancellationToken cancellationToken
    )
    {
        Uri address = VendorBlocks.Address(block);
        string file = VendorBlocks.FileName(block);
        string tooLarge = file + " is larger than " + (MaxFileBytes / (1024 * 1024)) + " MiB.";

        using HttpRequestMessage request = new(HttpMethod.Get, address);
        using HttpResponseMessage response = await client.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken
        );

        int status = (int)response.StatusCode;
        if (status is >= 300 and < 400)
            return (null, "IEEE redirected the request for " + file + ", and Porter follows no redirects.");

        if (response.StatusCode != HttpStatusCode.OK)
            return (null, "IEEE answered " + status + " for " + file + ".");

        // A handler that followed a redirect on its own would hide it; the answer must come from the address asked.
        if (response.RequestMessage?.RequestUri != address)
            return (null, "The answer for " + file + " came from another address.");

        if (response.Content.Headers.ContentLength > MaxFileBytes)
            return (null, tooLarge);

        await using Stream body = await response.Content.ReadAsStreamAsync(cancellationToken);
        byte[]? bytes = await ReadCappedAsync(body, cancellationToken);

        return bytes is null ? (null, tooLarge) : (bytes, null);
    }

    /// <returns>The stream's bytes, or null when it holds more than <see cref="MaxFileBytes"/>.</returns>
    private static async Task<byte[]?> ReadCappedAsync(Stream stream, CancellationToken cancellationToken)
    {
        using MemoryStream copy = new();
        byte[] buffer = new byte[81920];

        while (true)
        {
            int read = await stream.ReadAsync(buffer, cancellationToken);
            if (read == 0)
                return copy.ToArray();

            if (copy.Length + read > MaxFileBytes)
                return null;

            await copy.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
        }
    }

    /// <summary>Reads the snapshot's gzipped files from a folder.</summary>
    private static async Task<(VendorTable? Table, string? Error)> ReadFolderAsync(
        string folder,
        CancellationToken cancellationToken
    )
    {
        Dictionary<VendorBlock, byte[]> files = [];

        foreach (VendorBlock block in Enum.GetValues<VendorBlock>())
        {
            string path = Path.Combine(folder, VendorBlocks.FileName(block) + ".gz");

            try
            {
                await using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, true);
                (byte[]? bytes, string? error) = await DecompressAsync(stream, path, cancellationToken);
                if (bytes is null)
                    return (null, error);

                files[block] = bytes;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return (null, path + " couldn't be read: " + ex.Message);
            }
        }

        return Parse(files);
    }

    /// <summary>Reads the last download that changed the table from porter.db.</summary>
    private async Task<(VendorTable? Table, string? Error)> ReadStoredAsync(CancellationToken cancellationToken)
    {
        Dictionary<string, byte[]> stored;
        try
        {
            await using SqliteConnection connection = await _database.OpenConnectionAsync(cancellationToken);
            stored = await VendorRegistryCommands.SelectVendorRegistryFilesAsync(connection, cancellationToken)
                .ToDictionaryAsync(
                    static row => row.Registry,
                    static row => row.CsvGzip,
                    StringComparer.Ordinal,
                    cancellationToken
                );
        }
        catch (SqliteException ex)
        {
            return (null, "porter.db couldn't be read: " + ex.Message);
        }

        Dictionary<VendorBlock, byte[]> files = [];

        foreach (VendorBlock block in Enum.GetValues<VendorBlock>())
        {
            string registry = VendorBlocks.RegistryName(block);
            if (!stored.TryGetValue(registry, out byte[]? gzipped))
                return (null, "The stored download has no " + registry + " file.");

            using MemoryStream stream = new(gzipped, writable: false);
            (byte[]? bytes, string? error) = await DecompressAsync(stream, registry, cancellationToken);
            if (bytes is null)
                return (null, error);

            files[block] = bytes;
        }

        return Parse(files);
    }

    /// <param name="name">What the error calls the file.</param>
    /// <returns>The file, or null and the reason when it isn't gzip or is too large.</returns>
    private static async Task<(byte[]? Bytes, string? Error)> DecompressAsync(
        Stream gzipped,
        string name,
        CancellationToken cancellationToken
    )
    {
        try
        {
            await using GZipStream gzip = new(gzipped, CompressionMode.Decompress, leaveOpen: true);

            byte[]? bytes = await ReadCappedAsync(gzip, cancellationToken);
            return bytes is null
                ? (null, name + " is larger than " + (MaxFileBytes / (1024 * 1024)) + " MiB.")
                : (bytes, null);
        }
        catch (InvalidDataException ex)
        {
            return (null, name + " couldn't be read: " + ex.Message);
        }
    }

    private static (VendorTable? Table, string? Error) Parse(IReadOnlyDictionary<VendorBlock, byte[]> files) =>
        VendorTable.TryParse(files, out VendorTable? table, out string? error) ? (table, null) : (null, error);

    /// <summary>Replaces the stored download with these files, gzipped, in one transaction.</summary>
    private async Task StoreAsync(IReadOnlyDictionary<VendorBlock, byte[]> files)
    {
        List<(string Registry, byte[] Gzipped)> rows = [];

        foreach (KeyValuePair<VendorBlock, byte[]> file in files)
        {
            using MemoryStream compressed = new();
            await using (GZipStream gzip = new(compressed, CompressionLevel.SmallestSize, leaveOpen: true))
                await gzip.WriteAsync(file.Value, _stopping.Token);

            rows.Add((VendorBlocks.RegistryName(file.Key), compressed.ToArray()));
        }

        await using SqliteConnection connection = await _database.OpenConnectionAsync(_stopping.Token);
        await using SqliteTransaction transaction = connection.BeginTransaction();

        await VendorRegistryCommands.DeleteVendorRegistryFilesAsync(connection, _stopping.Token)
            .ExecuteAsync(_stopping.Token);

        foreach ((string registry, byte[] gzipped) in rows)
        {
            await VendorRegistryCommands.InsertVendorRegistryFileAsync(connection, registry, gzipped, _stopping.Token)
                .ExecuteAsync(_stopping.Token);
        }

        await transaction.CommitAsync(_stopping.Token);
    }

    private void RecordSuccess(bool stored)
    {
        lock (_lock)
        {
            DateTime now = _time.GetUtcNow().UtcDateTime;
            _state = _state with
            {
                RefreshedAt = now,
                StoredAt = stored ? now : _state.StoredAt,
                LastError = null,
                Failures = 0,
                LastFailureAt = null,
            };
            Arm();
        }
    }

    private void RecordFailure(string error)
    {
        lock (_lock)
        {
            _state = _state with
            {
                LastError = error,
                Failures = _state.Failures + 1,
                LastFailureAt = _time.GetUtcNow().UtcDateTime,
            };
            Arm();
        }
    }

    /// <summary>Writes the current state, one save at a time.</summary>
    private async Task SaveStateAsync(CancellationToken cancellationToken)
    {
        await _saveGate.WaitAsync(cancellationToken);
        try
        {
            VendorRegistryState state;
            lock (_lock)
                state = _state;

            await using SqliteConnection connection = await _database.OpenConnectionAsync(cancellationToken);
            await VendorRegistryCommands.UpsertVendorRegistryStateAsync(
                connection,
                state.RefreshIntervalDays,
                StoredTime.From(state.RefreshedAt),
                StoredTime.From(state.StoredAt),
                state.LastError,
                state.Failures,
                StoredTime.From(state.LastFailureAt),
                cancellationToken
            ).ExecuteAsync(cancellationToken);
        }
        finally
        {
            _saveGate.Release();
        }
    }

    private static async Task<VendorRegistryState> ReadStateAsync(
        SqliteDataSource database,
        LogManager log,
        CancellationToken cancellationToken
    )
    {
        VendorRegistryStateRow? row;
        try
        {
            await using SqliteConnection connection = await database.OpenConnectionAsync(cancellationToken);
            row = await VendorRegistryCommands.SelectVendorRegistryStateAsync(connection, cancellationToken)
                .FirstOrDefaultAsync(cancellationToken);
        }
        catch (SqliteException ex)
        {
            log.Write("The vendor registry's state couldn't be read, so its defaults are used.", ex);
            return DefaultState;
        }

        if ((row is null) || (row.RefreshIntervalDays < MinRefreshIntervalDays)
            || (row.RefreshIntervalDays > MaxRefreshIntervalDays))
        {
            return DefaultState;
        }

        return new VendorRegistryState(
            (int)row.RefreshIntervalDays,
            row.RefreshedAt?.UtcDateTime,
            row.StoredAt?.UtcDateTime,
            row.LastError,
            (int)Math.Clamp(row.Failures, 0, int.MaxValue),
            row.LastFailureAt?.UtcDateTime
        );
    }

    private static DateTime? ReadSnapshotDate(string folder)
    {
        try
        {
            string text = File.ReadAllText(Path.Combine(folder, SnapshotDateFileName)).Trim();
            return DateTimeOffset.TryParse(
                text,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal,
                out DateTimeOffset at
            )
                ? at.UtcDateTime
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
