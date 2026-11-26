#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using DnsServerCore.Api;
using DnsServerCore.Data;

namespace DnsServerCore;

public sealed partial class DnsWebService
{
    /// <summary>How long a restore waits before asking for the restart, so its response is delivered first.</summary>
    private static readonly TimeSpan RestartDelay = TimeSpan.FromSeconds(2);

    private DataStore? _data;
    private List<string> _restored = [];

    /// <summary>
    /// Raised when the service must be disposed and a new one started on the same config folder, which is how a
    /// staged restore is swapped in. The program hosting the service does that. With nothing listening, the restore
    /// stays staged until the next start.
    /// </summary>
    public event Action? RestartRequested;

    async Task IApiHost.BackupAsync(Stream zip, BackupParts parts, CancellationToken cancellationToken)
    {
        DataStore data = _data ?? throw new InvalidOperationException("The databases aren't open.");

        // What memory holds and a timer hasn't written yet goes into porter.db first.
        await _dnsServer.AuthZoneManager.SavePendingZonesAsync();
        await SaveSettingsAsync();
        await _authManager.FlushAsync();

        await DatabaseBackup.WriteAsync(
            data,
            _configFolder,
            zip,
            parts.HasFlag(BackupParts.Porter),
            parts.HasFlag(BackupParts.History),
            cancellationToken
        );
    }

    async Task IApiHost.StageRestoreAsync(Stream zip, BackupParts parts, CancellationToken cancellationToken)
    {
        DataStore data = _data ?? throw new InvalidOperationException("The databases aren't open.");

        using ZipArchive archive = new(zip, ZipArchiveMode.Read, leaveOpen: true, Encoding.UTF8);
        await DatabaseBackup.StageAsync(
            data,
            _configFolder,
            archive,
            parts.HasFlag(BackupParts.Porter),
            parts.HasFlag(BackupParts.History),
            cancellationToken
        );
    }

    void IApiHost.RestartSoon()
    {
        _ = Task.Run(
            async () =>
            {
                await Task.Delay(RestartDelay);

                Action? restart = RestartRequested;
                if (restart is null)
                {
                    _log.Write("A restore is staged. Nothing restarts this server by itself, so restart it to apply.");
                    return;
                }

                _log.Write("DNS Server is restarting to apply a staged restore.");
                restart();
            }
        );
    }

    /// <summary>
    /// Swaps a staged restore in before the databases open, and says what it put in place once the log has its
    /// settings.
    /// </summary>
    private async Task<DataStore> OpenDataAsync()
    {
        // A start after a stop opens the databases again, so the last start's threads stop first.
        DisposeData();

        _restored = DatabaseBackup.ApplyStaged(_configFolder);
        _data = await DataStore.OpenAsync(_configFolder, CancellationToken.None);
        return _data;
    }

    private void DisposeData()
    {
        _data?.Dispose();
        _data = null;
    }

    private void LogRestore()
    {
        if (_restored.Count == 0)
            return;

        _log.Write(
            "DNS Server started on a restored backup: " + string.Join(", ", _restored) + ". What each replaced is "
            + "beside it in '" + _configFolder + "' with '" + DatabaseBackup.ReplacedSuffix + "' in its name."
        );
    }
}
