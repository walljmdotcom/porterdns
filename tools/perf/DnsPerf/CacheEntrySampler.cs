using System;
using System.Diagnostics;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace DnsPerf;

/// <summary>
/// Reads the server's cache entry count once a second from the API's cache listing, the same number the web UI
/// shows, and keeps the highest.
/// </summary>
internal sealed class CacheEntrySampler : IAsyncDisposable
{
    private static readonly Uri CachePath = new("/api/v1/cache?limit=1", UriKind.Relative);

    private readonly ApiClient _api;
    private readonly bool _print;
    private readonly CancellationTokenSource _stop = new();
    private Task _loop = Task.CompletedTask;
    private long _max;

    private CacheEntrySampler(ApiClient api, bool print)
    {
        _api = api;
        _print = print;
    }

    public long Max => Interlocked.Read(ref _max);

    /// <summary>Signs in as admin on the web UI at <paramref name="webPort"/> on 127.0.0.1.</summary>
    public static async Task<CacheEntrySampler> SignInAsync(
        int webPort,
        string password,
        bool print,
        CancellationToken cancellationToken
    ) =>
        new(await ApiClient.SignInAsync(webPort, password, cancellationToken), print);

    public async Task<long> ReadAsync(CancellationToken cancellationToken)
    {
        using JsonDocument page = await _api.GetJsonAsync(CachePath, cancellationToken);
        return page.RootElement.GetProperty("totalEntries").GetInt64();
    }

    /// <summary>Samples once a second until <see cref="StopAsync"/>.</summary>
    public void Start()
    {
        _loop = Task.Run(SampleAsync);
    }

    public async Task StopAsync()
    {
        await _stop.CancelAsync();
        await _loop;
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
        _stop.Dispose();
        _api.Dispose();
    }

    private async Task SampleAsync()
    {
        Stopwatch clock = Stopwatch.StartNew();

        while (!_stop.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(1), _stop.Token);
                long entries = await ReadAsync(_stop.Token);
                if (entries > Interlocked.Read(ref _max))
                    Interlocked.Exchange(ref _max, entries);

                if (_print)
                    Report.Line($"cache entries at {clock.Elapsed.TotalSeconds:0.0} s of load: {entries}");
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                // An overloaded server can miss one read; the next second tries again.
                Report.Line($"cache entries: read failed: {ex.Message}");
            }
        }
    }
}
