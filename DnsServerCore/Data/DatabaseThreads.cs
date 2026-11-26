#nullable enable

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace DnsServerCore.Data;

/// <summary>
/// Threads of a database's own that run its work. SQLite blocks the thread a command runs on, even through the async
/// methods, so work run on the thread pool would hold pool threads that DNS answers wait for.
/// </summary>
/// <remarks>
/// An idle thread waits on a monitor rather than a semaphore that spins first. Work continues on these threads after
/// an await inside it, since an await resumes on the scheduler it started on.
/// </remarks>
internal sealed class DatabaseThreads : TaskScheduler, IDisposable
{
    private readonly Queue<Task> _queue = new();
    private readonly Thread[] _threads;
    private bool _stopping;

    public DatabaseThreads(string name, int count)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(count, 1);

        _threads = new Thread[count];
        for (int i = 0; i < count; i++)
        {
            _threads[i] = new Thread(Run) { IsBackground = true, Name = name + " " + (i + 1) };
            _threads[i].Start();
        }
    }

    public override int MaximumConcurrencyLevel => _threads.Length;

    /// <summary>Lets the threads finish the work already queued, then stop.</summary>
    public void Dispose()
    {
        lock (_queue)
        {
            _stopping = true;
            Monitor.PulseAll(_queue);
        }
    }

    protected override void QueueTask(Task task)
    {
        lock (_queue)
        {
            ObjectDisposedException.ThrowIf(_stopping, this);
            _queue.Enqueue(task);
            Monitor.Pulse(_queue);
        }
    }

    // Inlining would run the work on the caller's thread, which may be a pool thread.
    protected override bool TryExecuteTaskInline(Task task, bool taskWasPreviouslyQueued) => false;

    protected override IEnumerable<Task> GetScheduledTasks()
    {
        lock (_queue)
            return [.. _queue];
    }

    private void Run()
    {
        while (true)
        {
            Task task;
            lock (_queue)
            {
                while (_queue.Count == 0)
                {
                    if (_stopping)
                        return;

                    Monitor.Wait(_queue);
                }

                task = _queue.Dequeue();
            }

            TryExecuteTask(task);
        }
    }
}
