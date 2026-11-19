using System;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace DnsPerf;

/// <summary>
/// Reads the server's cache entry count once a second from the web console's dashboard stats, the
/// same number the console shows, and keeps the highest.
/// </summary>
internal sealed class CacheEntrySampler : IAsyncDisposable
{
    private readonly HttpClient _http;
    private readonly string _statsPath;
    private readonly bool _print;
    private readonly CancellationTokenSource _stop = new();
    private Task _loop = Task.CompletedTask;
    private long _max;

    private CacheEntrySampler(HttpClient http, string token, bool print)
    {
        _http = http;
        _statsPath = "/api/dashboard/stats/get?type=LastHour&token=" + Uri.EscapeDataString(token);
        _print = print;
    }

    public long Max => Interlocked.Read(ref _max);

    /// <summary>Signs in as admin on the web console at <paramref name="webPort"/> on 127.0.0.1.</summary>
    public static async Task<CacheEntrySampler> SignInAsync(
        int webPort,
        string password,
        bool print,
        CancellationToken cancellationToken
    )
    {
        HttpClient http = new()
        {
            BaseAddress = new Uri($"http://127.0.0.1:{webPort}"),
            Timeout = TimeSpan.FromSeconds(10),
        };
        try
        {
            string path = "/api/user/login?user=admin&pass=" + Uri.EscapeDataString(password);
            using JsonDocument login = await GetJsonAsync(http, path, cancellationToken);
            string token = login.RootElement.GetProperty("token").GetString()
                ?? throw new InvalidOperationException("The login reply held no token.");

            return new CacheEntrySampler(http, token, print);
        }
        catch
        {
            http.Dispose();
            throw;
        }
    }

    public async Task<long> ReadAsync(CancellationToken cancellationToken)
    {
        using JsonDocument stats = await GetJsonAsync(_http, _statsPath, cancellationToken);
        return stats.RootElement.GetProperty("response").GetProperty("stats").GetProperty("cachedEntries").GetInt64();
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
        _http.Dispose();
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

    private static async Task<JsonDocument> GetJsonAsync(
        HttpClient http,
        string path,
        CancellationToken cancellationToken
    )
    {
        using HttpResponseMessage response = await http.GetAsync(path, cancellationToken);
        response.EnsureSuccessStatusCode();
        await using Stream body = await response.Content.ReadAsStreamAsync(cancellationToken);
        JsonDocument document = await JsonDocument.ParseAsync(body, cancellationToken: cancellationToken);
        if (document.RootElement.GetProperty("status").GetString() != "ok")
        {
            string reply = document.RootElement.GetRawText();
            document.Dispose();
            throw new InvalidOperationException("The web console refused " + path.Split('?')[0] + ": " + reply);
        }

        return document;
    }
}
