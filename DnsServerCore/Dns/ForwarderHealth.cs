#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TechnitiumLibrary.Net.Dns;

namespace DnsServerCore.Dns;

internal enum ForwarderStatus
{
    /// <summary>Not asked yet.</summary>
    Untested,
    Up,
    Down,
}

/// <param name="LatencyMs">How long the last answer took; null when the last check got none.</param>
/// <param name="LastFailureAt">When a check last failed; null when none has.</param>
/// <param name="LastError">Why that check failed.</param>
internal sealed record ForwarderHealthView(
    NameServerAddress Forwarder,
    ForwarderStatus Status,
    double? LatencyMs,
    DateTime? LastFailureAt,
    string? LastError
);

/// <summary>Asks a forwarder one small question, and throws when it gets no answer.</summary>
internal delegate Task ForwarderProbe(NameServerAddress forwarder, CancellationToken cancellationToken);

/// <summary>
/// Whether each listed forwarder answers. Every minute each one is asked a small question of its own, apart from
/// the queries it is resolving, so one that has gone quiet is known before anybody waits on it. A forwarder that
/// goes down, or comes back, is reported once.
/// </summary>
internal sealed class ForwarderHealth : IAsyncDisposable
{
    private static readonly TimeSpan CheckInterval = TimeSpan.FromMinutes(1);

    private readonly Func<IReadOnlyList<NameServerAddress>> _forwarders;
    private readonly ForwarderProbe _probe;
    private readonly TimeProvider _time;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, ForwarderHealthView> _known = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _checking = new(1, 1);
    private ITimer? _timer;
    private bool _disposed;

    /// <param name="forwarders">The forwarders listed now.</param>
    public ForwarderHealth(Func<IReadOnlyList<NameServerAddress>> forwarders, ForwarderProbe probe, TimeProvider time)
    {
        _forwarders = forwarders;
        _probe = probe;
        _time = time;
    }

    /// <summary>Told when a forwarder that was up stops answering, and when one that was down answers again.</summary>
    public event Action<ForwarderHealthView>? Changed;

    public void Start()
    {
        _timer = _time.CreateTimer(_ => _ = CheckOnTimerAsync(), null, TimeSpan.FromSeconds(5), CheckInterval);
    }

    /// <summary>Each listed forwarder's health, in the order they are listed.</summary>
    public List<ForwarderHealthView> Views()
    {
        IReadOnlyList<NameServerAddress> forwarders = _forwarders();
        lock (_gate)
        {
            return
            [
                .. forwarders.Select(
                    forwarder => _known.GetValueOrDefault(KeyOf(forwarder))
                        ?? new ForwarderHealthView(forwarder, ForwarderStatus.Untested, null, null, null)
                ),
            ];
        }
    }

    /// <summary>Asks every listed forwarder now, all at once, and forgets the ones no longer listed.</summary>
    public async Task CheckAsync(CancellationToken cancellationToken)
    {
        await _checking.WaitAsync(cancellationToken);
        try
        {
            IReadOnlyList<NameServerAddress> forwarders = _forwarders();
            ForwarderHealthView[] results = await Task.WhenAll(
                forwarders.Select(forwarder => CheckOneAsync(forwarder, cancellationToken))
            );

            List<ForwarderHealthView> changed = [];
            lock (_gate)
            {
                HashSet<string> listed = [.. forwarders.Select(KeyOf)];
                foreach (string gone in _known.Keys.Where(key => !listed.Contains(key)).ToList())
                    _known.Remove(gone);

                foreach (ForwarderHealthView result in results)
                {
                    string key = KeyOf(result.Forwarder);
                    ForwarderHealthView? before = _known.GetValueOrDefault(key);
                    ForwarderHealthView now = result.Status == ForwarderStatus.Up
                        ? result with { LastFailureAt = before?.LastFailureAt, LastError = before?.LastError }
                        : result;
                    _known[key] = now;

                    // A first check that fails is news. A first check that passes is not.
                    bool wasUp = before is null || before.Status == ForwarderStatus.Up;
                    if ((now.Status == ForwarderStatus.Up) != wasUp)
                        changed.Add(now);
                }
            }

            foreach (ForwarderHealthView view in changed)
                Changed?.Invoke(view);
        }
        finally
        {
            _checking.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
            return;

        _disposed = true;
        if (_timer is not null)
            await _timer.DisposeAsync();
    }

    /// <summary>A forwarder is the same one while its protocol and address are.</summary>
    private static string KeyOf(NameServerAddress forwarder) => forwarder.Protocol + " " + forwarder.OriginalAddress;

    private async Task<ForwarderHealthView> CheckOneAsync(
        NameServerAddress forwarder,
        CancellationToken cancellationToken
    )
    {
        long started = Stopwatch.GetTimestamp();
        try
        {
            await _probe(forwarder, cancellationToken);
            double ms = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            return new ForwarderHealthView(forwarder, ForwarderStatus.Up, ms, null, null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // Whatever stopped the answer, the forwarder didn't give one, and the message says why.
            return new ForwarderHealthView(
                forwarder,
                ForwarderStatus.Down,
                null,
                _time.GetUtcNow().UtcDateTime,
                ex.Message
            );
        }
    }

    private async Task CheckOnTimerAsync()
    {
        if (_disposed)
            return;

        try
        {
            await CheckAsync(CancellationToken.None);
        }
        catch (ObjectDisposedException)
        {
            // Stopped while a check was starting.
        }
    }
}
