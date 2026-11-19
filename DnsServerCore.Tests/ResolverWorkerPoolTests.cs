using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DnsServerCore.Dns;
using Xunit;

namespace DnsServerCore.Tests;

/// <summary>
/// The pool the server runs recursive resolutions and zone refreshes on, driven directly with work items that
/// wait on gates the test opens.
/// </summary>
public sealed class ResolverWorkerPoolTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    // The scheduler the server runs the pool on.
    private readonly TaskScheduler _scheduler = TaskScheduler.Default;
    private readonly ConcurrentQueue<Exception> _errors = new();

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(16)]
    public async Task ManyItems_AllRun_AndConcurrencyNeverExceedsTheLimit(int limit)
    {
        using ResolverWorkerPool pool = NewPool(limit, queueSize: 1000);
        ConcurrencyMeter meter = new();
        TaskCompletionSource[] done = [.. Enumerable.Range(0, 200).Select(static _ => NewSignal())];

        foreach (TaskCompletionSource signal in done)
        {
            Assert.True(pool.TryQueue(async _ =>
            {
                await meter.RunAsync(TimeSpan.FromMilliseconds(1));
                signal.SetResult();
            }, null));
        }

        await Task.WhenAll(done.Select(static signal => signal.Task)).WaitAsync(Timeout, TestContext.Current.CancellationToken);

        Assert.InRange(meter.Max, 1, limit);
        Assert.Empty(_errors);
    }

    [Fact]
    public async Task FullQueue_RejectsWork_UntilAWorkerTakesAnItem()
    {
        using ResolverWorkerPool pool = NewPool(maximumConcurrency: 1, queueSize: 2);
        Gate first = new();
        Assert.True(pool.TryQueue(first.RunAsync, null));
        await first.Started.WaitAsync(Timeout, TestContext.Current.CancellationToken);

        Gate second = new();
        Assert.True(pool.TryQueue(second.RunAsync, null));
        Assert.True(pool.TryQueue(static _ => Task.CompletedTask, null));
        Assert.False(pool.TryQueue(static _ => Task.CompletedTask, null));

        first.Open();
        await second.Started.WaitAsync(Timeout, TestContext.Current.CancellationToken);
        Assert.True(pool.TryQueue(static _ => Task.CompletedTask, null));
        second.Open();
    }

    [Fact]
    public async Task Dispose_RejectsNewWork_AndQueuedWorkStillRuns()
    {
        ResolverWorkerPool pool = NewPool(maximumConcurrency: 1, queueSize: 10);
        Gate running = new();
        Gate queued = new();
        Assert.True(pool.TryQueue(running.RunAsync, null));
        Assert.True(pool.TryQueue(queued.RunAsync, null));
        await running.Started.WaitAsync(Timeout, TestContext.Current.CancellationToken);

        pool.Dispose();
        Assert.False(pool.TryQueue(static _ => Task.CompletedTask, null));

        running.Open();
        queued.Open();
        await Task.WhenAll(running.Finished, queued.Finished).WaitAsync(Timeout, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task ThrowingItem_IsReported_AndTheWorkerCarriesOn()
    {
        using ResolverWorkerPool pool = NewPool(maximumConcurrency: 1, queueSize: 10);
        TaskCompletionSource after = NewSignal();

        Assert.True(pool.TryQueue(static _ => throw new InvalidOperationException("sync"), null));
        Assert.True(pool.TryQueue(static async _ =>
        {
            await Task.Yield();
            throw new InvalidOperationException("async");
        }, null));
        Assert.True(pool.TryQueue(_ =>
        {
            after.SetResult();
            return Task.CompletedTask;
        }, null));

        await after.Task.WaitAsync(Timeout, TestContext.Current.CancellationToken);
        Assert.Equal(["sync", "async"], _errors.Select(static ex => ex.Message));
    }

    [Fact]
    public async Task RaisingTheLimit_StartsQueuedItemsAtOnce()
    {
        using ResolverWorkerPool pool = NewPool(maximumConcurrency: 1, queueSize: 10);
        Gate[] gates = [new(), new(), new()];
        foreach (Gate gate in gates)
            Assert.True(pool.TryQueue(gate.RunAsync, null));

        await gates[0].Started.WaitAsync(Timeout, TestContext.Current.CancellationToken);
        Assert.False(gates[1].Started.IsCompleted);

        pool.Reconfigure(maximumConcurrency: 3, queueSize: 10);

        await Task.WhenAll(gates.Select(static gate => gate.Started)).WaitAsync(Timeout, TestContext.Current.CancellationToken);
        Assert.Equal(3, pool.MaximumConcurrency);

        foreach (Gate gate in gates)
            gate.Open();
    }

    [Fact]
    public async Task LoweringTheLimit_LetsRunningItemsFinish_ThenRunsQueuedItemsOneAtATime()
    {
        using ResolverWorkerPool pool = NewPool(maximumConcurrency: 3, queueSize: 10);
        Gate[] running = [new(), new(), new()];
        foreach (Gate gate in running)
            Assert.True(pool.TryQueue(gate.RunAsync, null));

        await Task.WhenAll(running.Select(static gate => gate.Started)).WaitAsync(Timeout, TestContext.Current.CancellationToken);

        ConcurrencyMeter meter = new();
        TaskCompletionSource[] done = [NewSignal(), NewSignal(), NewSignal()];
        foreach (TaskCompletionSource signal in done)
        {
            Assert.True(pool.TryQueue(async _ =>
            {
                await meter.RunAsync(TimeSpan.FromMilliseconds(20));
                signal.SetResult();
            }, null));
        }

        pool.Reconfigure(maximumConcurrency: 1, queueSize: 10);
        foreach (Gate gate in running)
            gate.Open();

        await Task.WhenAll(running.Select(static gate => gate.Finished)).WaitAsync(Timeout, TestContext.Current.CancellationToken);
        await Task.WhenAll(done.Select(static signal => signal.Task)).WaitAsync(Timeout, TestContext.Current.CancellationToken);
        Assert.Equal(1, meter.Max);
    }

    private ResolverWorkerPool NewPool(int maximumConcurrency, int queueSize) =>
        new(maximumConcurrency, queueSize, _scheduler, _errors.Enqueue);

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>A work item that reports when it starts, then waits for the test to open it.</summary>
    private sealed class Gate
    {
        private readonly TaskCompletionSource _started = NewSignal();
        private readonly TaskCompletionSource _open = NewSignal();
        private readonly TaskCompletionSource _finished = NewSignal();

        public Task Started => _started.Task;

        public Task Finished => _finished.Task;

        public void Open() => _open.TrySetResult();

        public async Task RunAsync(object? _)
        {
            _started.SetResult();
            await _open.Task;
            _finished.SetResult();
        }
    }

    /// <summary>Counts items running <see cref="RunAsync"/> at once and keeps the highest count seen.</summary>
    private sealed class ConcurrencyMeter
    {
        private int _current;
        private int _max;

        public int Max => Volatile.Read(ref _max);

        public async Task RunAsync(TimeSpan duration)
        {
            int current = Interlocked.Increment(ref _current);
            int max = Volatile.Read(ref _max);
            while (current > max)
            {
                int seen = Interlocked.CompareExchange(ref _max, current, max);
                if (seen == max)
                    break;

                max = seen;
            }

            try
            {
                await Task.Delay(duration);
            }
            finally
            {
                Interlocked.Decrement(ref _current);
            }
        }
    }
}
