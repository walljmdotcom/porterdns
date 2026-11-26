#nullable enable

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace DnsServerCore.History;

/// <summary>
/// Sends the server log to Loki as well as to its file. Lines wait in memory and go out together every few
/// seconds, to Loki's push address, under the labels job and host. While Loki can't be reached the lines are kept
/// and sent again, up to a limit, past which the oldest are dropped: the file still has them.
/// </summary>
internal sealed class LokiShipper : IAsyncDisposable
{
    /// <summary>Lines held while Loki can't be reached, before the oldest are dropped.</summary>
    public const int MaxWaiting = 10_000;

    /// <summary>Lines sent in one request.</summary>
    public const int MaxBatch = 1000;

    public const string Job = "porterdns";

    private static readonly TimeSpan SendInterval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(10);

    private readonly Func<string> _url;
    private readonly Func<string> _host;
    private readonly LogManager _log;
    private readonly TimeProvider _time;
    private readonly HttpClient _http;
    private readonly Lock _gate = new();
    private readonly SemaphoreSlim _sending = new(1, 1);
    private readonly Queue<(DateTime At, string Line)> _waiting = new();
    private ITimer? _timer;
    private long _dropped;
    private bool _failing;
    private bool _disposed;

    /// <param name="url">The push address as it is set now; empty sends nothing and holds nothing.</param>
    /// <param name="host">The server's name, for the host label.</param>
    public LokiShipper(
        Func<string> url,
        Func<string> host,
        HttpMessageHandler handler,
        LogManager log,
        TimeProvider time
    )
    {
        _url = url;
        _host = host;
        _log = log;
        _time = time;
        _http = new HttpClient(handler) { Timeout = RequestTimeout };
    }

    /// <summary>Lines waiting to be sent.</summary>
    public int Waiting
    {
        get
        {
            lock (_gate)
                return _waiting.Count;
        }
    }

    public void Start()
    {
        _timer = _time.CreateTimer(_ => _ = SendOnTimerAsync(), null, SendInterval, SendInterval);
    }

    /// <summary>Takes a line the log just wrote. Does nothing while no address is set.</summary>
    public void Add(DateTime at, string line)
    {
        if (_disposed || (_url().Length == 0))
            return;

        lock (_gate)
        {
            if (_waiting.Count >= MaxWaiting)
            {
                _waiting.Dequeue();
                _dropped++;
            }

            _waiting.Enqueue((at, line));
        }
    }

    /// <summary>
    /// Sends the lines waiting, a batch a request, until none are left or a request fails. A failed batch stays at
    /// the front to go again. The first failure is logged, and so is the first success after it.
    /// </summary>
    /// <returns>Whether everything waiting was sent.</returns>
    public async Task<bool> SendAsync(CancellationToken cancellationToken)
    {
        await _sending.WaitAsync(cancellationToken);
        try
        {
            while (true)
            {
                string url = _url();
                (DateTime At, string Line)[] batch;
                lock (_gate)
                {
                    if (url.Length == 0)
                        _waiting.Clear();

                    if (_waiting.Count == 0)
                        return true;

                    batch = new (DateTime, string)[Math.Min(_waiting.Count, MaxBatch)];
                    int i = 0;
                    foreach ((DateTime, string) entry in _waiting)
                    {
                        if (i == batch.Length)
                            break;

                        batch[i++] = entry;
                    }
                }

                string? failure = await PostAsync(url, batch, cancellationToken);
                if (failure is not null)
                {
                    if (!_failing)
                    {
                        _failing = true;
                        _log.Write(
                            "The server log could not be sent to Loki at " + url + ": " + failure + " Porter keeps "
                            + "trying, and holds up to " + MaxWaiting + " lines meanwhile."
                        );
                    }

                    return false;
                }

                long dropped;
                lock (_gate)
                {
                    // A line dropped for room while the request ran is already off the front, and is passed over.
                    foreach ((DateTime _, string line) in batch)
                    {
                        if ((_waiting.Count > 0) && ReferenceEquals(_waiting.Peek().Line, line))
                            _waiting.Dequeue();
                    }

                    dropped = _dropped;
                    _dropped = 0;
                }

                if (_failing)
                {
                    _failing = false;
                    _log.Write(
                        "The server log reaches Loki again. " + dropped + " lines were dropped while it didn't."
                    );
                }
            }
        }
        finally
        {
            _sending.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
            return;

        _disposed = true;
        if (_timer is not null)
            await _timer.DisposeAsync();

        // One last try, so a clean stop's final lines arrive.
        using CancellationTokenSource timeout = new(RequestTimeout);
        try
        {
            await SendAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            // Loki didn't answer in time, and the file has the lines.
        }

        _http.Dispose();
    }

    private async Task SendOnTimerAsync()
    {
        if (_disposed)
            return;

        try
        {
            await SendAsync(CancellationToken.None);
        }
        catch (Exception ex) when (ex is ObjectDisposedException or OperationCanceledException)
        {
            // The shipper stopped while a send was starting.
        }
    }

    /// <returns>Why the request failed, or null when Loki took the lines.</returns>
    private async Task<string?> PostAsync(
        string url,
        (DateTime At, string Line)[] batch,
        CancellationToken cancellationToken
    )
    {
        ArrayBufferWriter<byte> body = new(batch.Length * 128);
        using (Utf8JsonWriter json = new(body))
        {
            json.WriteStartObject();
            json.WriteStartArray("streams");
            json.WriteStartObject();
            json.WriteStartObject("stream");
            json.WriteString("job", Job);
            json.WriteString("host", _host());
            json.WriteEndObject();
            json.WriteStartArray("values");
            foreach ((DateTime at, string line) in batch)
            {
                json.WriteStartArray();
                json.WriteStringValue(UnixNanoseconds(at));
                json.WriteStringValue(line);
                json.WriteEndArray();
            }

            json.WriteEndArray();
            json.WriteEndObject();
            json.WriteEndArray();
            json.WriteEndObject();
        }

        try
        {
            using ReadOnlyMemoryContent content = new(body.WrittenMemory);
            content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            using HttpResponseMessage response = await _http.PostAsync(
                new Uri(url, UriKind.RelativeOrAbsolute),
                content,
                cancellationToken
            );

            return response.IsSuccessStatusCode
                ? null
                : "It answered " + (int)response.StatusCode + " " + response.ReasonPhrase + ".";
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or UriFormatException)
        {
            return ex.Message;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return "It didn't answer within " + (int)RequestTimeout.TotalSeconds + " seconds.";
        }
    }

    private static string UnixNanoseconds(DateTime at) =>
        ((at.ToUniversalTime() - DateTime.UnixEpoch).Ticks * 100).ToString(CultureInfo.InvariantCulture);
}
