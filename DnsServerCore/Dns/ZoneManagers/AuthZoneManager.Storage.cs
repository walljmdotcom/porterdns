#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DnsServerCore.Dns.Zones;
using DnsServerCore.ZoneStorage;
using JMW.Database.Sqlite.Abstractions;
using Microsoft.Data.Sqlite;
using TechnitiumLibrary.IO;
using TechnitiumLibrary.Net.Dns.ResourceRecords;

namespace DnsServerCore.Dns.ZoneManagers;

/// <summary>
/// How the zones reach porter.db. Memory serves every query and read; a save writes each zone it names whole, in one
/// transaction. Only the DNS server's own manager is opened on porter.db; the managers that hold the built-in blocked,
/// allowed, and special zones keep nothing.
/// </summary>
public sealed partial class AuthZoneManager
{
    private const string ZonesFolderName = "zones";
    private const string ZoneFileExtension = ".zone";
    private const int SaveSoonMilliseconds = 5000;

    // Upstream deleted these files of its old built-in zones at load, so the import skips them.
    private static readonly string[] RetiredZoneFiles =
    [
        "localhost.zone",
        "1.0.0.127.in-addr.arpa.zone",
        "1.0.0.0.0.0.0.0.0.0.0.0.0.0.0.0.0.0.0.0.0.0.0.0.0.0.0.0.0.0.0.0.ip6.arpa.zone",
    ];

    private readonly SemaphoreSlim _storeGate = new(1, 1);
    private SqliteDataSource? _database;

    /// <summary>
    /// Loads every zone from porter.db, replacing any in memory. When porter.db doesn't hold the zones yet, imports
    /// upstream's zone files from the config folder's zones folder and from the config folder itself, where older
    /// releases kept them, and writes them in one transaction. The web service's start moves the files aside, and
    /// they are never read again.
    /// </summary>
    /// <exception cref="InvalidDataException">
    /// A zone file can't be read, or porter.db holds a zone the server can't take. No zone is loaded, nothing is
    /// written, and the caller fails the start.
    /// </exception>
    internal async Task OpenAsync(SqliteDataSource database, CancellationToken cancellationToken)
    {
        await _storeGate.WaitAsync(cancellationToken);
        try
        {
            await using SqliteConnection connection = await database.OpenConnectionAsync(cancellationToken);
            List<StoredZone>? stored = await StoredZone.ReadAllAsync(connection, cancellationToken);

            Flush();

            // Open before the zones load, so a change a loaded zone makes on its own, such as a secondary zone's first
            // refresh, waits on the timer instead of being dropped. The timer's write waits for this load to finish.
            _database = database;
            try
            {
                if (stored is null)
                {
                    IReadOnlyList<string> files = ImportZoneFiles();
                    await StoredZone.WriteAllAsync(connection, CaptureAll(), imported: true, cancellationToken);
                    LogImport(files);
                }
                else
                {
                    foreach (StoredZone zone in stored)
                    {
                        (AuthZoneInfo info, DnsResourceRecord[] records) = zone.ToZone();
                        try
                        {
                            AddLoaded(LoadZone(info, records));
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            // Anything the zone's load refuses means porter.db holds data the server can't serve.
                            throw StoredZone.Damaged("zone '" + info.DisplayName + "': " + ex.Message.TrimEnd('.'));
                        }
                    }

                    SortIndex();
                }
            }
            catch
            {
                _database = null;
                Flush();
                lock (_saveLock)
                {
                    _pendingSaveZones.Clear();
                }

                throw;
            }
        }
        finally
        {
            _storeGate.Release();
        }
    }

    /// <summary>Writes the zone to porter.db now, or deletes its rows when no zone of that name is left.</summary>
    /// <remarks>
    /// An API call that changes a zone awaits this before it answers. It takes no cancellation token: the change is
    /// already in memory, so a write cut short would leave porter.db behind what the server answers with.
    /// </remarks>
    /// <exception cref="SqliteException">The write failed. It is retried within seconds.</exception>
    public async Task SaveZoneAsync(string zoneName)
    {
        if (_database is null)
            return;

        string name = zoneName.ToLowerInvariant();
        lock (_saveLock)
        {
            _pendingSaveZones.Remove(name);
        }

        await WriteZonesAsync([name]);
    }

    /// <summary>
    /// Writes the zone to porter.db within a few seconds, for a change no request waits on: a zone transfer or
    /// refresh, DNSSEC key maintenance, record expiry, a dynamic update, or DHCP. Several changes to a zone in that
    /// time write once.
    /// </summary>
    public void SaveZoneSoon(string zoneName)
    {
        if (_database is null)
            return;

        lock (_saveLock)
        {
            if (_disposed || !_pendingSaveZones.Add(zoneName.ToLowerInvariant()))
                return;

            if (_pendingSaveZones.Count == 1)
                _saveTimer.Change(SaveSoonMilliseconds, Timeout.Infinite);
        }
    }

    /// <summary>Writes every zone waiting on <see cref="SaveZoneSoon"/> now, in one transaction.</summary>
    /// <exception cref="SqliteException">The write failed. It is retried within seconds.</exception>
    public async Task SavePendingZonesAsync()
    {
        if (_database is null)
            return;

        string[] names;
        lock (_saveLock)
        {
            if (_pendingSaveZones.Count == 0)
                return;

            names = [.. _pendingSaveZones];
            _pendingSaveZones.Clear();
        }

        await WriteZonesAsync(names);
    }

    /// <summary>Writes the zones still waiting on the timer, logging a failure. The server's stop runs this.</summary>
    internal async Task FlushAsync()
    {
        try
        {
            await SavePendingZonesAsync();
        }
        catch (Exception ex)
        {
            _dnsServer.LogManager.Write(ex);
        }
    }

    /// <summary>
    /// Loads the zone files of a backup into memory, replacing zones of the same names, and writes every zone to
    /// porter.db in one transaction. A file that can't be read is logged and skipped, as upstream's restore did.
    /// </summary>
    /// <param name="zoneFiles">Each file's name in the backup, for the log, and its bytes.</param>
    /// <param name="deleteExisting">Drop every zone first, so only the backup's remain.</param>
    internal async Task RestoreZonesAsync(IReadOnlyList<(string Name, byte[] Bytes)> zoneFiles, bool deleteExisting)
    {
        await _storeGate.WaitAsync();
        try
        {
            if (deleteExisting)
                Flush();

            foreach ((string name, byte[] bytes) in zoneFiles)
            {
                try
                {
                    if (GetAuthZoneInfo(ReadZoneName(bytes)) is AuthZoneInfo existing)
                        DeleteZone(existing);

                    using MemoryStream mS = new(bytes, false);
                    AddLoaded(LoadZoneFrom(mS, DateTime.UtcNow));
                    _dnsServer.LogManager.Write("DNS Server restored the zone file: " + name);
                }
                catch (Exception ex)
                {
                    _dnsServer.LogManager.Write("DNS Server failed to restore the zone file: " + name, ex);
                }
            }

            SortIndex();

            if (_database is not null)
            {
                await using SqliteConnection connection = await _database.OpenConnectionAsync(CancellationToken.None);
                await StoredZone.WriteAllAsync(connection, CaptureAll(), imported: false, CancellationToken.None);
            }
        }
        finally
        {
            _storeGate.Release();
        }
    }

    /// <summary>Each zone in upstream's zone file format, under the name its zone file had, for a backup.</summary>
    internal List<(string Name, byte[] Bytes)> BackupZoneFiles()
    {
        List<(string Name, byte[] Bytes)> files = [];
        foreach (AuthZoneInfo zone in GetAllZones())
        {
            using MemoryStream mS = new();
            WriteZoneTo(zone.Name, mS);
            if (mS.Length > 0)
                files.Add((zone.Name.ToLowerInvariant() + ZoneFileExtension, mS.ToArray()));
        }

        return files;
    }

    private async Task WriteZonesAsync(IReadOnlyCollection<string> names)
    {
        await _storeGate.WaitAsync();
        try
        {
            // An open that failed while this write waited leaves nothing to write to.
            if (_database is not SqliteDataSource database)
                return;

            // Captured with the gate held, so a later capture of the same zone is never written over by an earlier one.
            List<StoredZone> zones = [];
            foreach (string name in names)
            {
                if (GetAuthZoneInfo(name, true) is AuthZoneInfo zone)
                    zones.Add(Capture(zone));
            }

            await using SqliteConnection connection = await database.OpenConnectionAsync(CancellationToken.None);
            await StoredZone.WriteAsync(connection, names, zones, CancellationToken.None);
        }
        catch
        {
            lock (_saveLock)
            {
                if (!_disposed)
                {
                    foreach (string name in names)
                        _pendingSaveZones.Add(name);

                    _saveTimer.Change(SaveSoonMilliseconds, Timeout.Infinite);
                }
            }

            throw;
        }
        finally
        {
            _storeGate.Release();
        }
    }

    private async Task SaveFromTimerAsync()
    {
        try
        {
            await SavePendingZonesAsync();
        }
        catch (Exception ex) when (ex is not ObjectDisposedException)
        {
            _dnsServer.LogManager.Write(ex);
        }
    }

    private StoredZone Capture(AuthZoneInfo zone)
    {
        List<DnsResourceRecord> records = [];
        ListAllZoneRecords(zone.Name, records);
        return StoredZone.Capture(zone, records);
    }

    private List<StoredZone> CaptureAll() =>
        [.. GetAllZones().Select(zone => GetAuthZoneInfo(zone.Name, true)).OfType<AuthZoneInfo>().Select(Capture)];

    /// <summary>Loads every zone file upstream would load, in name order, failing on the first it can't read.</summary>
    /// <returns>The files read.</returns>
    private List<string> ImportZoneFiles()
    {
        string configFolder = _dnsServer.ConfigFolder;
        string zonesFolder = Path.Combine(configFolder, ZonesFolderName);

        List<string> files = Directory.Exists(zonesFolder) ? [.. ZoneFilesIn(zonesFolder)] : [];

        // Releases before the zones folder kept zone files in the config folder, and upstream moved them at load.
        foreach (string oldFile in ZoneFilesIn(configFolder))
        {
            string moved = Path.Combine(zonesFolder, Path.GetFileName(oldFile));
            if (File.Exists(moved))
            {
                throw new InvalidDataException(
                    "DNS Server found the zone file '" + Path.GetFileName(oldFile) + "' in both '" + configFolder
                    + "' and '" + zonesFolder + "', so no zone was imported into porter.db. Remove the one that's "
                    + "out of date and start again."
                );
            }

            files.Add(oldFile);
        }

        files.Sort(StringComparer.Ordinal);

        foreach (string file in files)
        {
            try
            {
                using FileStream fS = new(file, FileMode.Open, FileAccess.Read);
                AddLoaded(LoadZoneFrom(fS, File.GetLastWriteTimeUtc(fS.SafeFileHandle)));
            }
            catch (Exception ex)
            {
                throw new InvalidDataException(
                    "DNS Server could not import the zone file '" + file + "' into porter.db, so no zone was "
                    + "imported: " + ex.Message + " Fix or remove the file and start again.",
                    ex
                );
            }
        }

        SortIndex();
        return files;
    }

    private static IEnumerable<string> ZoneFilesIn(string folder) =>
        Directory.GetFiles(folder, "*" + ZoneFileExtension, SearchOption.TopDirectoryOnly)
            .Where(static file => !RetiredZoneFiles.Contains(Path.GetFileName(file), StringComparer.OrdinalIgnoreCase));

    private void LogImport(IReadOnlyList<string> files)
    {
        if (files.Count == 0)
        {
            _dnsServer.LogManager.Write(
                "DNS Server found no zone files to import. porter.db holds the zones from now on."
            );
            return;
        }

        foreach (string file in files)
        {
            _dnsServer.LogManager.Write(
                "DNS Server imported the zone file '" + file + "' into porter.db. It is no longer read."
            );
        }
    }

    private void AddLoaded(AuthZoneInfo zoneInfo)
    {
        _zoneIndexLock.EnterWriteLock();
        try
        {
            _zoneIndex.Add(zoneInfo);
        }
        finally
        {
            _zoneIndexLock.ExitWriteLock();
        }
    }

    private void SortIndex()
    {
        _zoneIndexLock.EnterWriteLock();
        try
        {
            _zoneIndex.Sort();
        }
        finally
        {
            _zoneIndexLock.ExitWriteLock();
        }
    }

    /// <summary>The name of the zone a zone file holds, read the way <see cref="LoadZoneFrom"/> reads it.</summary>
    private static string ReadZoneName(byte[] zoneFile)
    {
        using MemoryStream mS = new(zoneFile, false);
        using BinaryReader bR = new(mS);

        if ((bR.ReadByte() != 'D') || (bR.ReadByte() != 'Z'))
            throw new InvalidDataException("DnsServer zone file format is invalid.");

        switch (bR.ReadByte())
        {
            case 2:
                _ = bR.ReadInt32();
                return new DnsResourceRecord(mS).Name;

            case 3:
                _ = bR.ReadBoolean();
                _ = bR.ReadInt32();
                return new DnsResourceRecord(mS).Name;

            case 4:
                _ = bR.ReadByte();
                return mS.ReadShortString();

            default:
                throw new InvalidDataException("DNS Zone file version not supported.");
        }
    }
}
