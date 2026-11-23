#nullable enable

using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using DnsServerCore.Dns;
using JMW.Database.Sqlite.Abstractions;
using Microsoft.Data.Sqlite;

namespace DnsServerCore.Settings;

/// <summary>
/// How the server's settings reach porter.db: the log's, the console's, and the DNS server's. Memory serves every
/// read; each save writes all of it again in one transaction.
/// </summary>
internal sealed class SettingsStorage : IAsyncDisposable
{
    public const string DnsConfigFileName = "dns.config";
    public const string WebServiceConfigFileName = "webservice.config";
    public const string LogConfigFileName = "log.config";
    private const int SaveSoonMilliseconds = 5000;

    private readonly string _configFolder;
    private readonly LogManager _log;
    private readonly DnsServer _dnsServer;
    private readonly DnsWebService _webService;
    private readonly SemaphoreSlim _saveGate = new(1, 1);
    private readonly Lock _pendingLock = new();
    private readonly Timer _saveTimer;
    private SqliteDataSource? _database;
    private bool _savePending;
    private bool _disposed;

    public SettingsStorage(string configFolder, LogManager log, DnsServer dnsServer, DnsWebService webService)
    {
        _configFolder = configFolder;
        _log = log;
        _dnsServer = dnsServer;
        _webService = webService;
        _saveTimer = new Timer(_ => _ = SaveFromTimerAsync());
    }

    /// <summary>
    /// Whether this start found no settings in porter.db and no webservice.config, and so took the console's
    /// defaults, as a server's first start does.
    /// </summary>
    public bool MadeDefaultConsoleSettings { get; private set; }

    /// <summary>
    /// Loads every setting from porter.db. When porter.db holds none yet, imports upstream's log.config,
    /// webservice.config, and dns.config from the config folder, taking the defaults and DNS_SERVER_* variables for
    /// any that's missing, and writes the result in one transaction. The web service's start moves the files aside,
    /// and they are never read again.
    /// </summary>
    /// <exception cref="InvalidDataException">
    /// porter.db holds only part of the settings or a value the server can't take, or an upstream file can't be
    /// read. Nothing is written, and the caller fails the start.
    /// </exception>
    public async Task OpenAsync(SqliteDataSource database, CancellationToken cancellationToken)
    {
        await _saveGate.WaitAsync(cancellationToken);
        try
        {
            await using SqliteConnection connection = await database.OpenConnectionAsync(cancellationToken);
            StoredSettings? stored = await StoredSettings.ReadAsync(connection, cancellationToken);

            bool write;
            if (stored is null)
            {
                Import();
                _webService.LoadConsoleCertificates(fromPorterDb: false);
                write = true;
            }
            else
            {
                Load(stored);
                write = _webService.LoadConsoleCertificates(fromPorterDb: true);
            }

            if (write)
                await Capture().WriteAsync(connection, cancellationToken);

            _database = database;
            _dnsServer.CertificateChanged = SaveSoon;
        }
        finally
        {
            _saveGate.Release();
        }
    }

    /// <summary>Writes every setting to porter.db now. A settings change is saved this way before it returns.</summary>
    /// <remarks>
    /// Takes no cancellation token: the change is already in memory, so a save cut short would leave porter.db
    /// behind what the server runs on.
    /// </remarks>
    /// <exception cref="SqliteException">The write failed. It is retried within seconds.</exception>
    public async Task SaveAsync()
    {
        await _saveGate.WaitAsync();
        try
        {
            await WriteNowAsync();
        }
        finally
        {
            _saveGate.Release();
        }
    }

    /// <summary>
    /// Writes every setting to porter.db within a few seconds, for a change no request waits on: a renewed
    /// certificate file, or the console's listeners going back to the addresses that worked.
    /// </summary>
    public void SaveSoon()
    {
        lock (_pendingLock)
        {
            if (_savePending || _disposed)
                return;

            _savePending = true;
            _saveTimer.Change(SaveSoonMilliseconds, Timeout.Infinite);
        }
    }

    public async ValueTask DisposeAsync()
    {
        bool pending;
        lock (_pendingLock)
        {
            if (_disposed)
                return;

            _disposed = true;
            pending = _savePending;
        }

        await _saveTimer.DisposeAsync();
        _dnsServer.CertificateChanged = null;

        if (pending && (_database is not null))
        {
            try
            {
                await SaveAsync();
            }
            catch (Exception ex)
            {
                _log.Write(ex);
            }
        }

        _saveGate.Dispose();
    }

    private StoredSettings Capture() =>
        new(_dnsServer.CaptureSettings(), _webService.CaptureConsoleSettings(), _log.CaptureSettings());

    private void Load(StoredSettings stored)
    {
        try
        {
            _log.LoadSettings(stored.ServerLog);
            _dnsServer.LoadSettings(stored.Dns);
            _webService.LoadConsoleSettings(stored.Console);
        }
        catch (Exception ex) when (
            ex is InvalidDataException or ArgumentException or FormatException or OverflowException
                or NotSupportedException
        )
        {
            throw StoredSettings.Damaged(ex.Message);
        }
    }

    /// <summary>Reads each upstream file in the config folder, or takes the defaults for one that's missing.</summary>
    private void Import()
    {
        string logConfig = Path.Combine(_configFolder, LogConfigFileName);
        string webServiceConfig = Path.Combine(_configFolder, WebServiceConfigFileName);
        string dnsConfig = Path.Combine(_configFolder, DnsConfigFileName);
        string reading = logConfig;

        try
        {
            using (FileStream? stream = OpenIfThere(logConfig))
                _log.ImportConfig(stream);

            reading = webServiceConfig;
            using (FileStream? stream = OpenIfThere(webServiceConfig))
            {
                if (stream is null)
                    ThrowIfPreV14DnsConfigFile(dnsConfig);

                _webService.ImportConsoleConfig(stream);
                MadeDefaultConsoleSettings = stream is null;
            }

            reading = dnsConfig;
            using (FileStream? stream = OpenIfThere(dnsConfig))
                _dnsServer.ImportConfig(stream);
        }
        catch (Exception ex) when (
            ex is IOException or InvalidDataException or ArgumentException or FormatException or OverflowException
                or NotSupportedException or UnauthorizedAccessException
        )
        {
            throw new InvalidDataException(
                "DNS Server could not import '" + reading + "' into porter.db, so nothing was imported: " + ex.Message,
                ex
            );
        }

        foreach (string file in (string[])[logConfig, webServiceConfig, dnsConfig])
        {
            _log.Write(
                File.Exists(file)
                    ? "DNS Server imported '" + file + "' into porter.db. It is no longer read."
                    : "DNS Server found no '" + file + "', so porter.db starts with its default settings."
            );
        }
    }

    private static FileStream? OpenIfThere(string file) =>
        File.Exists(file) ? new FileStream(file, FileMode.Open, FileAccess.Read) : null;

    /// <summary>
    /// Refuses a dns.config from before upstream v14, which came without a webservice.config and can't be read here.
    /// </summary>
    private static void ThrowIfPreV14DnsConfigFile(string dnsConfigFile)
    {
        if (!File.Exists(dnsConfigFile))
            return;

        Span<byte> format = stackalloc byte[2];

        using (FileStream fS = new(dnsConfigFile, FileMode.Open, FileAccess.Read))
        {
            if ((fS.ReadAtLeast(format, format.Length, false) < format.Length) || !format.SequenceEqual("DS"u8))
                return;
        }

        throw new InvalidDataException(
            "The DNS config file '" + dnsConfigFile + "' is in the single-file config format from before Technitium "
            + "DNS Server v14.0, which this build cannot read. Start a Technitium DNS Server release from v14.0 "
            + "through v15.6.2 once on this config folder to migrate it, then try again. The file was not changed."
        );
    }

    /// <summary>Writes every setting, with <see cref="_saveGate"/> held. The timer retries a failed write.</summary>
    private async Task WriteNowAsync()
    {
        SqliteDataSource database = _database ?? throw new InvalidOperationException("The settings aren't open.");

        lock (_pendingLock)
        {
            _savePending = false;
        }

        try
        {
            await using SqliteConnection connection = await database.OpenConnectionAsync(CancellationToken.None);
            await Capture().WriteAsync(connection, CancellationToken.None);
        }
        catch
        {
            lock (_pendingLock)
            {
                if (!_disposed)
                {
                    _savePending = true;
                    _saveTimer.Change(SaveSoonMilliseconds, Timeout.Infinite);
                }
            }

            throw;
        }
    }

    private async Task SaveFromTimerAsync()
    {
        lock (_pendingLock)
        {
            if (!_savePending)
                return;
        }

        try
        {
            await SaveAsync();
        }
        catch (Exception ex) when (ex is not ObjectDisposedException)
        {
            _log.Write(ex);
        }
    }
}
