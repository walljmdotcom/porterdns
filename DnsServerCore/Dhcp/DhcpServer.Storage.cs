#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using DnsServerCore.Data;
using Microsoft.Data.Sqlite;

namespace DnsServerCore.Dhcp;

/// <summary>
/// How the scopes reach porter.db. Memory serves every request; a save writes each scope it names whole, in one
/// transaction. A server never opened on porter.db keeps nothing.
/// </summary>
public sealed partial class DhcpServer
{
    private const string ScopeFileExtension = ".scope";

    private readonly SemaphoreSlim _storeGate = new(1, 1);

    // Scopes whose write failed, by name, for upkeep to write again.
    private readonly HashSet<string> _unsavedScopes = [];

    private Database? _database;

    // True from the load at start until the stop drops the scopes. A save outside that time finds no scope in memory,
    // and would delete each scope it names from porter.db.
    private bool _scopesLoaded;

    /// <summary>
    /// Opens the server on porter.db. When porter.db doesn't hold the scopes yet, imports upstream's scope files from
    /// the scopes folder and writes them in one transaction, or writes the default scope when there is no such folder,
    /// as on a first start. The web service's start moves the files aside, and they are never read again.
    /// <see cref="StartAsync"/> loads the scopes.
    /// </summary>
    /// <exception cref="InvalidDataException">
    /// A scope file can't be read, or porter.db holds scopes with no record of their import. Nothing is written, and
    /// the caller fails the start.
    /// </exception>
    internal async Task OpenAsync(Database database, CancellationToken cancellationToken)
    {
        await _storeGate.WaitAsync(cancellationToken);
        try
        {
            if (await database.RunAsync(StoredScope.ReadAllAsync, cancellationToken) is null)
            {
                (List<StoredScope> scopes, List<string> files) = ReadScopeFiles();
                await database.RunAsync((c, ct) => StoredScope.WriteAllAsync(c, scopes, ct), cancellationToken);
                LogImport(scopes, files);
            }

            _database = database;
        }
        finally
        {
            _storeGate.Release();
        }
    }

    /// <summary>Writes the scope to porter.db now, or deletes its rows when no scope of that name is left.</summary>
    /// <remarks>
    /// An API call that changes a scope awaits this before it answers. It takes no cancellation token: the change is
    /// already in memory, so a write cut short would leave porter.db behind what the server leases from.
    /// </remarks>
    /// <exception cref="SqliteException">The write failed. Upkeep retries it within seconds.</exception>
    public Task SaveScopeAsync(string name) => SaveScopesAsync([name]);

    /// <summary>
    /// Writes every scope to porter.db now. An API request that may have changed a scope awaits this before it
    /// answers, since a scope's settings change through its setters, which mark nothing.
    /// </summary>
    /// <exception cref="SqliteException">The write failed. Upkeep retries it within seconds.</exception>
    public Task SaveAllScopesAsync() => SaveScopesAsync([.. _scopes.Keys]);

    private async Task SaveScopesAsync(HashSet<string> names)
    {
        if (names.Count == 0)
            return;

        await _storeGate.WaitAsync();
        try
        {
            if ((_database is not Database database) || !_scopesLoaded)
                return;

            // Captured with the gate held, so a later capture of the same scope is never written over by an earlier
            // one.
            List<StoredScope> scopes = [];
            foreach (string name in names)
            {
                if (_scopes.TryGetValue(name, out Scope? scope))
                    scopes.Add(scope.Capture());
            }

            await database.RunAsync((c, ct) => StoredScope.WriteAsync(c, names, scopes, ct), CancellationToken.None);

            lock (_unsavedScopes)
            {
                _unsavedScopes.ExceptWith(names);
            }
        }
        catch
        {
            lock (_unsavedScopes)
            {
                _unsavedScopes.UnionWith(names);
            }

            throw;
        }
        finally
        {
            _storeGate.Release();
        }
    }

    /// <summary>
    /// Writes the scopes whose leases, reservations, or declined addresses changed since the last run, and those an
    /// earlier write failed on.
    /// </summary>
    private async Task SaveModifiedScopesAsync()
    {
        DateTime now = DateTime.UtcNow;

        HashSet<string> names;
        lock (_unsavedScopes)
        {
            names = [.. _unsavedScopes];
        }

        foreach (KeyValuePair<string, Scope> scope in _scopes)
        {
            if (scope.Value.LastModified >= _lastModifiedScopesSavedOn)
                names.Add(scope.Key);
        }

        _lastModifiedScopesSavedOn = now;

        await SaveScopesAsync(names);
    }

    /// <summary>
    /// Loads every scope porter.db holds and starts turning on those that were on, which can wait for their interface
    /// to come up.
    /// </summary>
    private async Task LoadStoredScopesAsync()
    {
        await _storeGate.WaitAsync();
        try
        {
            List<StoredScope> stored = [];
            if (_database is Database database)
                stored = await database.RunAsync(StoredScope.ReadAllAsync, CancellationToken.None) ?? [];

            List<Scope> scopes = [];
            try
            {
                foreach (StoredScope storedScope in stored)
                {
                    try
                    {
                        scopes.Add(new Scope(storedScope, _log, this));
                    }
                    catch (Exception ex) when (ex is InvalidDataException or ArgumentException)
                    {
                        throw StoredScope.Damaged(
                            "scope '" + storedScope.Scope.Name + "': " + ex.Message.TrimEnd('.')
                        );
                    }
                }
            }
            catch
            {
                foreach (Scope scope in scopes)
                    scope.Dispose();

                throw;
            }

            foreach (Scope scope in scopes)
            {
                try
                {
                    RegisterScope(scope);
                }
                catch (DhcpServerException ex)
                {
                    // Upstream skipped a scope file whose range overlapped a loaded scope's, and so does this.
                    _log.Write("DHCP Server failed to load scope: " + scope.Name, ex);
                    scope.Dispose();
                    continue;
                }

                _ = ActivateLoadedScopeAsync(scope);
            }

            _lastModifiedScopesSavedOn = DateTime.UtcNow;
            _scopesLoaded = true;
        }
        finally
        {
            _storeGate.Release();
        }
    }

    private async Task ActivateLoadedScopeAsync(Scope scope)
    {
        try
        {
            if (scope.Enabled && !await ActivateScopeAsync(scope, waitForInterface: true))
                scope.SetEnabled(false);

            _log.Write("DHCP Server successfully loaded scope: " + scope.Name);
        }
        catch (Exception ex)
        {
            _log.Write("DHCP Server failed to load scope: " + scope.Name, ex);
        }
    }

    /// <summary>Writes the scopes changed since the last save, logging a failure, then drops every scope.</summary>
    private async Task CloseStoredScopesAsync()
    {
        try
        {
            await SaveModifiedScopesAsync();
        }
        catch (Exception ex)
        {
            _log.Write(ex);
        }

        await _storeGate.WaitAsync();
        try
        {
            _scopesLoaded = false;
            UnloadAllScopes();

            lock (_unsavedScopes)
            {
                _unsavedScopes.Clear();
            }
        }
        finally
        {
            _storeGate.Release();
        }
    }

    /// <summary>Reads every scope file in the scopes folder, in name order, failing on the first it can't read.
    /// </summary>
    /// <returns>The scopes to store and the files read.</returns>
    private (List<StoredScope> Scopes, List<string> Files) ReadScopeFiles()
    {
        // Upstream made the folder and this scope together on its first start, so no folder means a first start.
        if (!Directory.Exists(_scopesFolder))
        {
            using Scope defaultScope = NewDefaultScope();
            return ([defaultScope.Capture()], []);
        }

        List<string> files =
            [.. Directory.GetFiles(_scopesFolder, "*" + ScopeFileExtension, SearchOption.TopDirectoryOnly)];
        files.Sort(StringComparer.Ordinal);

        List<StoredScope> scopes = [];
        Dictionary<string, string> fileOf = new(StringComparer.Ordinal);

        foreach (string file in files)
        {
            StoredScope stored;
            try
            {
                using FileStream fS = new(file, FileMode.Open, FileAccess.Read);
                using Scope scope = new(fS, _log, this);
                stored = scope.Capture();
            }
            catch (Exception ex)
            {
                throw new InvalidDataException(
                    "DHCP Server could not import the scope file '" + file + "' into porter.db, so no scope was "
                    + "imported: " + ex.Message + " Fix or remove the file and start again.",
                    ex
                );
            }

            if (!fileOf.TryAdd(stored.Scope.Name, file))
            {
                throw new InvalidDataException(
                    "DHCP Server found the scope '" + stored.Scope.Name + "' in both '" + fileOf[stored.Scope.Name]
                    + "' and '" + file + "', so no scope was imported into porter.db. Remove the one that's out of "
                    + "date and start again."
                );
            }

            scopes.Add(stored);
        }

        return (scopes, files);
    }

    private Scope NewDefaultScope()
    {
        Scope scope = new(
            "Default",
            false,
            IPAddress.Parse("192.168.1.1"),
            IPAddress.Parse("192.168.1.254"),
            IPAddress.Parse("255.255.255.0"),
            _log,
            this
        );

        scope.Exclusions = [new Exclusion(IPAddress.Parse("192.168.1.1"), IPAddress.Parse("192.168.1.10"))];
        scope.RouterAddress = IPAddress.Parse("192.168.1.1");
        scope.UseThisDnsServer = true;
        scope.DomainName = "home";
        scope.LeaseTimeDays = 1;
        scope.IgnoreClientIdentifierOption = true;

        return scope;
    }

    private void LogImport(List<StoredScope> scopes, List<string> files)
    {
        if (files.Count == 0)
        {
            _log.Write(
                scopes.Count == 0
                    ? "DHCP Server found no scope files to import. porter.db holds the scopes from now on."
                    : "DHCP Server made the default scope. porter.db holds the scopes from now on."
            );
            return;
        }

        foreach (string file in files)
            _log.Write("DHCP Server imported the scope file '" + file + "' into porter.db. It is no longer read.");
    }
}
