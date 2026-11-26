using System;
using System.Threading.Tasks;
using DnsServerCore.Data;
using DnsServerCore.Dns;
using DnsServerCore.Tests.Auth;
using DnsServerCore.Tests.Config;
using Xunit;

namespace DnsServerCore.Tests.Statistics;

/// <summary>
/// A DNS server's statistics opened on history.db in a config folder, as the web service opens them. The folder's
/// upstream stat files are written first, so the first rig on a folder imports them.
/// </summary>
internal sealed class StatsRig : IAsyncDisposable
{
    private readonly LogManager _log;
    private readonly DnsServer _server;
    private readonly bool _ownsFolder;
    private bool _stopped;

    private StatsRig(ConfigFolder folder, LogManager log, DnsServer server, bool ownsFolder)
    {
        Folder = folder;
        _log = log;
        _server = server;
        _ownsFolder = ownsFolder;
    }

    public ConfigFolder Folder { get; }

    public StatsManager Stats => _server.StatsManager;

    public AnsweredQueryQueue Queries => _server.AnsweredQueries;

    /// <summary>A rig on a new config folder, which is deleted with the rig.</summary>
    public static Task<StatsRig> StartAsync(Action<ConfigFolder> writeFiles)
    {
        ConfigFolder folder = new();
        writeFiles(folder);
        return StartAsync(folder, ownsFolder: true);
    }

    /// <summary>A rig on the caller's folder, which outlives it, so a second rig on the folder is a restart.</summary>
    public static Task<StatsRig> StartAsync(ConfigFolder folder) => StartAsync(folder, ownsFolder: false);

    /// <summary>Stops the server, which writes the minutes that have ended.</summary>
    public async Task StopAsync()
    {
        if (_stopped)
            return;

        _stopped = true;
        await _server.DisposeAsync();
        await _log.DisposeAsync();
    }

    /// <summary>The one number a query of history.db answers, such as a count.</summary>
    public async Task<long> NumberAsync(string sql) =>
        (long)((await AuthStore.RowsAsync(Folder.Path, sql, DatabaseName.History))[0][0] ?? 0L);

    public async ValueTask DisposeAsync()
    {
        await StopAsync();

        if (_ownsFolder)
            Folder.Dispose();
    }

    private static async Task<StatsRig> StartAsync(ConfigFolder folder, bool ownsFolder)
    {
        LogManager log = new(false, folder.Path);
        DnsServer server = ServerConfigCompatibilityTests.NewServer(folder, log);

        DataStore data = await DataStore.OpenAsync(folder.Path, TestContext.Current.CancellationToken);
        await server.StatsManager.OpenAsync(data.History, TestContext.Current.CancellationToken);

        return new StatsRig(folder, log, server, ownsFolder);
    }
}
