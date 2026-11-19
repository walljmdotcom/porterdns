#nullable enable

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace DnsServerCore.Dns;

/// <summary>
/// Runs queued work on a task scheduler, at most <see cref="MaximumConcurrency"/> items at a time. Workers start
/// on demand and exit when the queue is empty, so queuing an item starts at most one worker and wakes none,
/// and an idle pool holds no tasks.
/// </summary>
internal sealed class ResolverWorkerPool : IDisposable
{
    private static readonly Func<object?, Task> s_runWorker =
        static state => state is ResolverWorkerPool pool ? pool.RunWorkerAsync() : Task.CompletedTask;

    private readonly Lock _lock = new();
    private readonly Queue<WorkItem> _queue = new();
    private readonly TaskScheduler _scheduler;
    private readonly Action<Exception> _onError;

    private int _maximumConcurrency;
    private int _queueSize;
    private int _running;
    private bool _disposed;

    /// <param name="maximumConcurrency">Most items running at once.</param>
    /// <param name="queueSize">Most items waiting for a worker. Queuing fails beyond this.</param>
    /// <param name="scheduler">Where workers run, and so where the work's continuations run.</param>
    /// <param name="onError">Receives an exception thrown by an item, after which the worker carries on.</param>
    public ResolverWorkerPool(int maximumConcurrency, int queueSize, TaskScheduler scheduler, Action<Exception> onError)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maximumConcurrency, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(queueSize, 1);
        ArgumentNullException.ThrowIfNull(scheduler);
        ArgumentNullException.ThrowIfNull(onError);

        _maximumConcurrency = maximumConcurrency;
        _queueSize = queueSize;
        _scheduler = scheduler;
        _onError = onError;
    }

    public int MaximumConcurrency => Volatile.Read(ref _maximumConcurrency);

    /// <summary>
    /// Queues <paramref name="work"/>. Returns false when the queue is full or the pool is disposed.
    /// </summary>
    public bool TryQueue(Func<object?, Task> work, object? state)
    {
        ArgumentNullException.ThrowIfNull(work);

        bool startWorker;
        lock (_lock)
        {
            if (_disposed || (_queue.Count >= _queueSize))
                return false;

            _queue.Enqueue(new WorkItem(work, state));

            startWorker = _running < _maximumConcurrency;
            if (startWorker)
                _running++;
        }

        if (startWorker)
            StartWorker();

        return true;
    }

    /// <summary>
    /// Changes the limits in place. Raising the concurrency starts workers for queued items at once. Lowering it
    /// lets running items finish, and workers above the new limit exit instead of taking more.
    /// </summary>
    public void Reconfigure(int maximumConcurrency, int queueSize)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maximumConcurrency, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(queueSize, 1);

        int toStart;
        lock (_lock)
        {
            _maximumConcurrency = maximumConcurrency;
            _queueSize = queueSize;

            toStart = Math.Max(0, Math.Min(_queue.Count, maximumConcurrency - _running));
            _running += toStart;
        }

        for (int i = 0; i < toStart; i++)
            StartWorker();
    }

    /// <summary>Stops accepting work. Items already queued still run.</summary>
    public void Dispose()
    {
        lock (_lock)
            _disposed = true;
    }

    private void StartWorker() =>
        _ = Task.Factory.StartNew(
            s_runWorker,
            this,
            CancellationToken.None,
            TaskCreationOptions.DenyChildAttach,
            _scheduler
        );

    private async Task RunWorkerAsync()
    {
        while (TryTake(out WorkItem item))
        {
            try
            {
                await item.Work(item.State);
            }
            catch (Exception ex)
            {
                _onError(ex);
            }
        }
    }

    /// <summary>Takes the next item, or counts this worker out if the queue is empty or the limit dropped.</summary>
    private bool TryTake(out WorkItem item)
    {
        lock (_lock)
        {
            if ((_running <= _maximumConcurrency) && _queue.TryDequeue(out item))
                return true;

            _running--;
            item = default;
            return false;
        }
    }

    private readonly record struct WorkItem(Func<object?, Task> Work, object? State);
}
