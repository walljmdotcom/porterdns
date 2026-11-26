#nullable enable

using System;
using System.Threading;
using System.Threading.Tasks;
using JMW.Database.Sqlite.Abstractions;
using Microsoft.Data.Sqlite;

namespace DnsServerCore.Data;

/// <summary>Work on one open connection, run on the database's own threads.</summary>
internal delegate Task DatabaseWork(SqliteConnection connection, CancellationToken cancellationToken);

/// <summary>Work on one open connection that returns a result, run on the database's own threads.</summary>
internal delegate Task<T> DatabaseWork<T>(SqliteConnection connection, CancellationToken cancellationToken);

/// <summary>
/// One of Porter's databases. Its work runs on <see cref="DatabaseThreads"/> of its own, so a slow query or a long
/// write holds one of those, never a thread-pool thread that DNS answers need.
/// </summary>
internal sealed class Database : IDisposable
{
    private const int ThreadCount = 2;

    private readonly SqliteDataSource _source;
    private readonly DatabaseThreads _threads;
    private readonly TaskFactory _factory;

    public Database(SqliteDataSource source, string name)
    {
        _source = source;
        _threads = new DatabaseThreads(name, ThreadCount);
        _factory = new TaskFactory(
            CancellationToken.None,
            TaskCreationOptions.DenyChildAttach,
            TaskContinuationOptions.None,
            _threads
        );
    }

    /// <summary>
    /// Opens a connection on the database's threads and runs <paramref name="work"/> there, closing the connection
    /// after. Work queued behind other work waits for a thread.
    /// </summary>
    public Task RunAsync(DatabaseWork work, CancellationToken cancellationToken) =>
        _factory.StartNew(
            async () =>
            {
                await using SqliteConnection connection = await _source.OpenConnectionAsync(cancellationToken);
                await work(connection, cancellationToken);
            },
            cancellationToken
        ).Unwrap();

    /// <inheritdoc cref="RunAsync(DatabaseWork, CancellationToken)"/>
    public Task<T> RunAsync<T>(DatabaseWork<T> work, CancellationToken cancellationToken) =>
        _factory.StartNew(
            async () =>
            {
                await using SqliteConnection connection = await _source.OpenConnectionAsync(cancellationToken);
                return await work(connection, cancellationToken);
            },
            cancellationToken
        ).Unwrap();

    public void Dispose() => _threads.Dispose();
}
