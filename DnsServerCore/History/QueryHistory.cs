#nullable enable

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using DnsServerCore.Api;
using DnsServerCore.ApplicationCommon;
using DnsServerCore.Blocking;
using DnsServerCore.Data;
using DnsServerCore.Dns;
using Microsoft.Data.Sqlite;
using TechnitiumLibrary.Net.Dns;
using TechnitiumLibrary.Net.Dns.ResourceRecords;

namespace DnsServerCore.History;

/// <summary>How a query ended, as the queries table numbers it.</summary>
internal enum QueryResult
{
    /// <summary>Answered from a zone this server holds.</summary>
    Local = 0,
    Resolved = 1,
    Cached = 2,
    Blocked = 3,

    /// <summary>The server sent no answer.</summary>
    Dropped = 4,
}

/// <summary>What blocked a query, as the queries table numbers it.</summary>
internal enum BlockedBy
{
    List = 0,
    Rule = 1,
    Pattern = 2,

    /// <summary>The resolver Porter forwards to answered that the name is blocked.</summary>
    Upstream = 3,
}

/// <param name="QueryDays">Days a query row is kept; 0 keeps it forever.</param>
/// <param name="StatDays">Days a 15-minute bucket is kept; 0 keeps it forever.</param>
/// <param name="HideAddresses">Store a keyed hash in place of each client's address and device.</param>
/// <param name="LokiUrl">Where the server log is also sent; empty sends it nowhere.</param>
internal sealed record HistoryOptions(bool LogQueries, int QueryDays, int StatDays, bool HideAddresses, string LokiUrl);

/// <summary>Which queries to read. A null member matches everything.</summary>
/// <param name="To">Queries before this time.</param>
/// <param name="Domain">A name, which matches itself and its subdomains.</param>
internal sealed record QueryFilter(
    DateTimeOffset? From,
    DateTimeOffset? To,
    string? DeviceId,
    string? Domain,
    QueryResult? Result,
    int? Type,
    int? Rcode,
    int? Protocol
);

/// <param name="NextBefore">The id to read the next page before, or null at the end.</param>
internal sealed record QueryPage(IReadOnlyList<QueryRow> Items, long? NextBefore);

/// <summary>Where the next page of names grouped by <see cref="QueryHistory.DomainsAsync"/> starts.</summary>
/// <param name="LastId">
/// The newest query the first page counted. Later pages count none newer, so each name keeps the count and place the
/// first page gave it.
/// </param>
/// <param name="Queries">The count of the last name on the page before.</param>
/// <param name="Name">The last name on the page before.</param>
internal readonly record struct QueryDomainCursor(long LastId, long Queries, string Name);

internal sealed record QueryDomainPage(IReadOnlyList<QueryDomainRow> Items, QueryDomainCursor? Next);

/// <summary>How many queries ended each way, and with which response code.</summary>
internal readonly record struct StatCounts(
    long Local,
    long Cached,
    long Resolved,
    long Blocked,
    long Dropped,
    long NoError,
    long NxDomain,
    long ServerFailure,
    long Refused
)
{
    public long Queries => Local + Cached + Resolved + Blocked + Dropped;

    public static StatCounts operator +(StatCounts a, StatCounts b) =>
        new(
            a.Local + b.Local,
            a.Cached + b.Cached,
            a.Resolved + b.Resolved,
            a.Blocked + b.Blocked,
            a.Dropped + b.Dropped,
            a.NoError + b.NoError,
            a.NxDomain + b.NxDomain,
            a.ServerFailure + b.ServerFailure,
            a.Refused + b.Refused
        );
}

internal readonly record struct StatBucket(DateTimeOffset Start, StatCounts Counts);

/// <param name="Buckets">Every bucket in the range, oldest first, with zeros where nothing was asked.</param>
/// <param name="Devices">Known devices that asked anything in the range.</param>
internal sealed record StatSeries(IReadOnlyList<StatBucket> Buckets, StatCounts Totals, long Devices);

internal sealed record DeviceTotals(string DeviceId, long Queries, long Blocked);

internal sealed record DomainTotals(string Name, long Queries, long Blocked);

/// <summary>A name blocked in the range, with what blocked it most recently.</summary>
internal sealed record BlockedDomainTotals(
    string Name,
    long Queries,
    BlockedBy? Source,
    long? ListId,
    long? RuleId,
    string? Rule
);

/// <summary>
/// The query log and the statistics the web UI charts, in history.db. Each finished query becomes a row, and every
/// query is counted in a bucket for its 15 minutes and device. The DNS server's answered-query thread reports queries
/// here, memory holds them for a moment, and a timer writes them in one transaction, so no query waits on the disk.
/// </summary>
/// <remarks>
/// The rows read back are the written ones, so every read writes what is waiting first. What history keeps is a
/// setting, held in porter.db, and changing it never rewrites rows already stored.
/// </remarks>
internal sealed class QueryHistory : IAsyncDisposable
{
    public const int MaxDays = 3650;

    /// <summary>The span of one stored bucket.</summary>
    public static readonly TimeSpan BucketSpan = TimeSpan.FromMinutes(15);

    private const int MaxAnswerRecords = 8;
    private const int HashBytes = 8;

    private static readonly TimeSpan FlushInterval = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan CleanupInterval = TimeSpan.FromHours(1);

    private readonly Database _history;
    private readonly Database _porter;
    private readonly LogManager _log;
    private readonly DeviceOfAddress _deviceOf;
    private readonly TimeProvider _time;

    private readonly Lock _gate = new();
    private readonly SemaphoreSlim _writing = new(1, 1);
    private List<PendingQuery> _pending = [];
    private Dictionary<(long Start, string DeviceId), Counter> _counters = [];
    private readonly QueryTotalsCounter _totals = new();
    private long _nextId = 1;

    private volatile HistoryOptions _options = new(true, 30, 365, false, "");
    private byte[] _addressKey = [];
    private ITimer? _flushTimer;
    private ITimer? _cleanupTimer;
    private bool _disposed;

    private QueryHistory(
        Database history,
        Database porter,
        LogManager log,
        DeviceOfAddress deviceOf,
        TimeProvider time
    )
    {
        _history = history;
        _porter = porter;
        _log = log;
        _deviceOf = deviceOf;
        _time = time;
    }

    /// <summary>Told each query row as it is recorded, before it is written. A handler must not block.</summary>
    public event Action<QueryRow>? Logged;

    public HistoryOptions Options => _options;

    /// <summary>
    /// Every query counted since the server started, for the Prometheus metrics. Deleting the statistics leaves
    /// these alone.
    /// </summary>
    public QueryTotals Totals
    {
        get
        {
            lock (_gate)
                return _totals.Totals;
        }
    }

    /// <summary>Reads what history keeps, which porter.db holds since it is a setting.</summary>
    public static Task<HistoryOptionsRow> ReadOptionsAsync(Database porter, CancellationToken cancellationToken) =>
        porter.RunAsync(
            static async (c, ct) => await HistoryOptionsCommands.SelectHistoryOptionsAsync(c, ct).SingleAsync(ct),
            cancellationToken
        );

    /// <summary>Takes the options <see cref="ReadOptionsAsync"/> read, and finds the next query id.</summary>
    /// <remarks>Reads only history.db, so a failure here is history.db's.</remarks>
    public static async Task<QueryHistory> OpenAsync(
        Database history,
        Database porter,
        HistoryOptionsRow row,
        LogManager log,
        DeviceOfAddress deviceOf,
        TimeProvider time,
        CancellationToken cancellationToken
    )
    {
        QueryHistory manager = new(history, porter, log, deviceOf, time);
        manager._addressKey = row.AddressKey;
        manager._options = new HistoryOptions(
            row.LogQueries,
            (int)row.QueryDays,
            (int)row.StatDays,
            row.HideAddresses,
            row.LokiUrl
        );

        manager._nextId = await history.RunAsync(
            static async (c, ct) => (await HistoryCommands.SelectMaxQueryIdAsync(c, ct).SingleAsync(ct) ?? 0) + 1,
            cancellationToken
        );
        return manager;
    }

    /// <summary>Starts the timers that write what is waiting and delete what is too old to keep.</summary>
    public void Start()
    {
        _flushTimer = _time.CreateTimer(_ => RunOnTimer(FlushAsync), null, FlushInterval, FlushInterval);
        _cleanupTimer = _time.CreateTimer(
            _ => RunOnTimer(ct => DeleteOldAsync(ct)),
            null,
            TimeSpan.FromMinutes(1),
            CleanupInterval
        );
    }

    /// <summary>
    /// Counts a finished query and, when queries are logged and its question was read, queues its row. A query the
    /// server sent no answer to is listed as dropped. Called on the answered-query thread, one query at a time.
    /// </summary>
    public void Record(AnsweredQuery query)
    {
        HistoryOptions options = _options;
        IPAddress address = query.RemoteEP.Address;
        string? deviceId = options.HideAddresses ? null : _deviceOf(address);
        DnsDatagram? response = query.Response;
        QueryResult result = response is null ? QueryResult.Dropped : ResultOf(query.ResponseType);
        long start = BucketStart(new DateTimeOffset(DateTime.SpecifyKind(query.At, DateTimeKind.Utc)));

        PendingQuery? pending = null;
        if (options.LogQueries && (query.Request is { Question.Count: > 0 } request))
        {
            long id = Interlocked.Increment(ref _nextId) - 1;
            pending = Describe(id, query, request, response, result, deviceId, options.HideAddresses ? address : null);
        }

        lock (_gate)
        {
            (long, string) key = (start, deviceId ?? "");
            if (!_counters.TryGetValue(key, out Counter? counter))
            {
                counter = new Counter();
                _counters.Add(key, counter);
            }

            counter.Add(result, response?.RCODE);
            _totals.Add(query.ResponseType, response?.RCODE, address);

            if (pending is not null)
                _pending.Add(pending);
        }

        if (pending is not null)
            Logged?.Invoke(pending.Row);
    }

    /// <summary>Writes the rows and counts that are waiting, in one transaction.</summary>
    public async Task FlushAsync(CancellationToken cancellationToken)
    {
        await _writing.WaitAsync(cancellationToken);
        try
        {
            List<PendingQuery> rows;
            Dictionary<(long Start, string DeviceId), Counter> counters;
            lock (_gate)
            {
                if ((_pending.Count == 0) && (_counters.Count == 0))
                    return;

                rows = _pending;
                counters = _counters;
                _pending = [];
                _counters = [];
            }

            await _history.RunAsync((c, ct) => WriteAsync(c, rows, counters, ct), cancellationToken);
        }
        finally
        {
            _writing.Release();
        }
    }

    /// <summary>Writes the rows, their daily sums, and the bucket counts in one transaction.</summary>
    private static async Task WriteAsync(
        SqliteConnection connection,
        List<PendingQuery> rows,
        Dictionary<(long Start, string DeviceId), Counter> counters,
        CancellationToken cancellationToken
    )
    {
        await using SqliteTransaction transaction = connection.BeginTransaction();
        SqliteConnection c = connection;
        CancellationToken ct = cancellationToken;

        foreach (PendingQuery pending in rows)
        {
            QueryRow row = pending.Row;
            await HistoryCommands.InsertQueryAsync(
                c,
                row.Id,
                row.At,
                row.DeviceId,
                row.Client,
                pending.ClientHash,
                row.Name,
                ReverseName(row.Name),
                row.Type,
                row.Result,
                row.Rcode,
                row.Protocol,
                row.DurationUs,
                row.Answer,
                row.BlockedSource,
                row.BlockedListId,
                row.BlockedRuleId,
                row.BlockedRule,
                row.Via,
                ct
            ).ExecuteAsync(ct);
        }

        foreach (((long day, string name), DomainDay sums) in SumByDayAndName(rows))
        {
            await HistoryCommands.UpsertDomainDayAsync(
                c,
                DateTimeOffset.FromUnixTimeMilliseconds(day),
                name,
                sums.Queries,
                sums.Blocked,
                sums.LastBlockedId,
                ct
            ).ExecuteAsync(ct);
        }

        foreach (((long start, string deviceId), Counter counter) in counters)
        {
            StatCounts n = counter.Counts;
            await HistoryCommands.UpsertStatBucketAsync(
                c,
                DateTimeOffset.FromUnixTimeMilliseconds(start),
                deviceId,
                n.Local,
                n.Cached,
                n.Resolved,
                n.Blocked,
                n.Dropped,
                n.NoError,
                n.NxDomain,
                n.ServerFailure,
                n.Refused,
                ct
            ).ExecuteAsync(ct);
        }

        await transaction.CommitAsync(ct);
    }

    /// <summary>A page of queries, newest first.</summary>
    /// <param name="before">Reads queries older than this id; null starts at the newest.</param>
    /// <param name="after">Reads only queries newer than this id, which is how a stream catches up; null for all.
    /// </param>
    public async Task<QueryPage> PageAsync(
        QueryFilter filter,
        long? before,
        int limit,
        CancellationToken cancellationToken,
        long? after = null
    )
    {
        await FlushAsync(cancellationToken);
        return await _history.RunAsync((c, ct) => PageAsync(c, filter, before, limit, after, ct), cancellationToken);
    }

    private static async Task<QueryPage> PageAsync(
        SqliteConnection connection,
        QueryFilter filter,
        long? before,
        int limit,
        long? after,
        CancellationToken cancellationToken
    )
    {
        SqliteConnection c = connection;
        CancellationToken ct = cancellationToken;

        if (await ScopeAsync(c, filter, filter.From, filter.To, ct) is not QueryScope scope)
            return new QueryPage([], null);

        (long firstId, long lastId, (string From, string Before)? names) = scope;
        if (before is long cursor)
            lastId = Math.Min(lastId, cursor - 1);

        if (after is long seen)
            firstId = Math.Max(firstId, seen + 1);

        if (firstId > lastId)
            return new QueryPage([], null);

        long? result = (long?)filter.Result;
        long take = limit + 1L;

        IAsyncEnumerable<QueryRow> command;
        if (filter.DeviceId is string deviceId)
        {
            command = HistoryCommands.SelectQueriesByDeviceAsync(
                c,
                deviceId,
                firstId,
                lastId,
                names?.From,
                names?.Before,
                result,
                filter.Type,
                filter.Rcode,
                filter.Protocol,
                take,
                ct
            );
        }
        else if (names is (string nameFrom, string nameBefore))
        {
            command = HistoryCommands.SelectQueriesByDomainAsync(
                c,
                nameFrom,
                nameBefore,
                firstId,
                lastId,
                result,
                filter.Type,
                filter.Rcode,
                filter.Protocol,
                take,
                ct
            );
        }
        else
        {
            command = HistoryCommands.SelectQueriesAsync(
                c,
                firstId,
                lastId,
                result,
                filter.Type,
                filter.Rcode,
                filter.Protocol,
                take,
                ct
            );
        }

        List<QueryRow> rows = await command.ToListAsync(ct);
        if (rows.Count <= limit)
            return new QueryPage(rows, null);

        rows.RemoveAt(rows.Count - 1);
        return new QueryPage(rows, rows[^1].Id);
    }

    /// <summary>
    /// How many queries the filter matches, by result. The filter's own result is left out, so the web UI can show
    /// every result's count beside the one picked. Reads every row in the time range.
    /// </summary>
    public async Task<Dictionary<QueryResult, long>> CountsAsync(
        QueryFilter filter,
        CancellationToken cancellationToken
    )
    {
        await FlushAsync(cancellationToken);
        return await _history.RunAsync((c, ct) => CountsAsync(c, filter, ct), cancellationToken);
    }

    private static async Task<Dictionary<QueryResult, long>> CountsAsync(
        SqliteConnection connection,
        QueryFilter filter,
        CancellationToken cancellationToken
    )
    {
        SqliteConnection c = connection;
        CancellationToken ct = cancellationToken;

        Dictionary<QueryResult, long> counts = [];
        bool needsRows = (filter.Domain is not null) || (filter.Type is not null) || (filter.Rcode is not null)
            || (filter.Protocol is not null);

        if (needsRows)
        {
            await AddRowCountsAsync(c, counts, filter, filter.From, filter.To, ct);
            return counts;
        }

        // Filtered by time and device alone, whole 15-minute buckets are summed from the bucket counts, and only the
        // part-buckets at each end are counted from rows. The range is kept within the stored rows, since buckets
        // outlive them.
        QueryTimesRow times = await HistoryCommands.SelectQueryTimesAsync(c, ct).FirstAsync(ct);
        if (times is not { FirstAt: long firstAt, LastAt: long lastAt })
            return counts;

        long fromMs = Math.Max(filter.From?.ToUnixTimeMilliseconds() ?? long.MinValue, firstAt);
        long toMs = Math.Min(filter.To?.ToUnixTimeMilliseconds() ?? long.MaxValue, lastAt + 1);
        if (fromMs >= toMs)
            return counts;

        long span = (long)BucketSpan.TotalMilliseconds;
        long wholeFrom = (fromMs + span - 1) / span * span;
        long wholeTo = toMs / span * span;
        DateTimeOffset from = DateTimeOffset.FromUnixTimeMilliseconds(fromMs);
        DateTimeOffset to = DateTimeOffset.FromUnixTimeMilliseconds(toMs);

        if (wholeFrom >= wholeTo)
        {
            await AddRowCountsAsync(c, counts, filter, from, to, ct);
            return counts;
        }

        DateTimeOffset bucketsFrom = DateTimeOffset.FromUnixTimeMilliseconds(wholeFrom);
        DateTimeOffset bucketsTo = DateTimeOffset.FromUnixTimeMilliseconds(wholeTo);
        await AddRowCountsAsync(c, counts, filter, from, bucketsFrom, ct);
        await AddRowCountsAsync(c, counts, filter, bucketsTo, to, ct);

        StatResultTotalsRow totals = await HistoryCommands
            .SelectStatResultTotalsAsync(c, bucketsFrom, bucketsTo, filter.DeviceId, ct)
            .FirstAsync(ct);
        Add(counts, QueryResult.Local, totals.Local);
        Add(counts, QueryResult.Cached, totals.Cached);
        Add(counts, QueryResult.Resolved, totals.Resolved);
        Add(counts, QueryResult.Blocked, totals.Blocked);
        Add(counts, QueryResult.Dropped, totals.Dropped);
        return counts;
    }

    /// <summary>
    /// Adds the count of each result among the rows from <paramref name="from"/> to before <paramref name="to"/>
    /// that the filter matches, apart from its result, read through the device or name index when it has one.
    /// </summary>
    private static async Task AddRowCountsAsync(
        SqliteConnection connection,
        Dictionary<QueryResult, long> counts,
        QueryFilter filter,
        DateTimeOffset? from,
        DateTimeOffset? to,
        CancellationToken cancellationToken
    )
    {
        SqliteConnection c = connection;
        CancellationToken ct = cancellationToken;
        if (await ScopeAsync(c, filter, from, to, ct) is not QueryScope scope)
            return;

        (long firstId, long lastId, (string From, string Before)? names) = scope;
        IAsyncEnumerable<QueryCountRow> command;
        if (names is (string nameFrom, string nameBefore))
        {
            command = HistoryCommands.SelectQueryCountsByDomainAsync(c, nameFrom, nameBefore, firstId, lastId,
                filter.DeviceId, filter.Type, filter.Rcode, filter.Protocol, ct);
        }
        else if (filter.DeviceId is string deviceId)
        {
            command = HistoryCommands.SelectQueryCountsByDeviceAsync(c, deviceId, firstId, lastId, filter.Type,
                filter.Rcode, filter.Protocol, ct);
        }
        else
        {
            command = HistoryCommands.SelectQueryCountsAsync(c, firstId, lastId, filter.Type, filter.Rcode,
                filter.Protocol, ct);
        }

        foreach (QueryCountRow row in await command.ToListAsync(ct))
            Add(counts, (QueryResult)row.Result, row.Queries);
    }

    private static void Add(Dictionary<QueryResult, long> counts, QueryResult result, long? queries)
    {
        if (queries is long n && (n > 0))
            counts[result] = counts.GetValueOrDefault(result) + n;
    }

    /// <summary>
    /// A page of the names the filter's queries asked for, each once, most asked first and then by name. Every page
    /// groups every row the filter reads, so it costs the same however far in it starts.
    /// </summary>
    /// <param name="after">Where the page starts, from the page before; null for the first page.</param>
    public async Task<QueryDomainPage> DomainsAsync(
        QueryFilter filter,
        QueryDomainCursor? after,
        int limit,
        CancellationToken cancellationToken
    )
    {
        await FlushAsync(cancellationToken);
        return await _history.RunAsync((c, ct) => DomainsAsync(c, filter, after, limit, ct), cancellationToken);
    }

    private static async Task<QueryDomainPage> DomainsAsync(
        SqliteConnection connection,
        QueryFilter filter,
        QueryDomainCursor? after,
        int limit,
        CancellationToken cancellationToken
    )
    {
        SqliteConnection c = connection;
        CancellationToken ct = cancellationToken;

        if (await ScopeAsync(c, filter, filter.From, filter.To, ct) is not QueryScope scope)
            return new QueryDomainPage([], null);

        (long firstId, long lastId, (string From, string Before)? names) = scope;
        lastId = after is QueryDomainCursor cursor
            ? Math.Min(lastId, cursor.LastId)
            : Math.Min(lastId, await HistoryCommands.SelectMaxQueryIdAsync(c, ct).SingleAsync(ct) ?? 0);
        if (firstId > lastId)
            return new QueryDomainPage([], null);

        long? result = (long?)filter.Result;
        long? afterQueries = after?.Queries;
        string? afterName = after?.Name;
        long take = limit + 1L;

        IAsyncEnumerable<QueryDomainRow> command;
        if (names is (string nameFrom, string nameBefore))
        {
            command = HistoryCommands.SelectQueryDomainsByDomainAsync(c, nameFrom, nameBefore, firstId, lastId,
                filter.DeviceId, result, filter.Type, filter.Rcode, filter.Protocol, afterQueries, afterName, take, ct);
        }
        else if (filter.DeviceId is string deviceId)
        {
            command = HistoryCommands.SelectQueryDomainsByDeviceAsync(c, deviceId, firstId, lastId, result,
                filter.Type, filter.Rcode, filter.Protocol, afterQueries, afterName, take, ct);
        }
        else
        {
            command = HistoryCommands.SelectQueryDomainsAsync(c, firstId, lastId, result, filter.Type, filter.Rcode,
                filter.Protocol, afterQueries, afterName, take, ct);
        }

        List<QueryDomainRow> rows = await command.ToListAsync(ct);
        if (rows.Count <= limit)
            return new QueryDomainPage(rows, null);

        rows.RemoveAt(rows.Count - 1);
        QueryDomainRow last = rows[^1];
        return new QueryDomainPage(rows, new QueryDomainCursor(lastId, last.Queries ?? 0, last.Name));
    }

    /// <summary>
    /// The counts from <paramref name="from"/> to <paramref name="to"/> in buckets of <paramref name="span"/>, which
    /// is a whole number of stored buckets, counted from <paramref name="from"/>.
    /// </summary>
    public Task<StatSeries> StatsAsync(
        DateTimeOffset from,
        DateTimeOffset to,
        TimeSpan span,
        string? deviceId,
        CancellationToken cancellationToken
    )
    {
        int count = (int)Math.Max(0, Math.Ceiling((to - from) / span));
        DateTimeOffset[] starts = new DateTimeOffset[count];
        for (int i = 0; i < count; i++)
            starts[i] = from + (span * i);

        return StatsAsync(from, to, starts, deviceId, cancellationToken);
    }

    /// <summary>
    /// The counts from <paramref name="from"/> to <paramref name="to"/> in buckets that start at
    /// <paramref name="starts"/>, oldest first, each on a stored bucket's start and the first at
    /// <paramref name="from"/>. Each bucket runs to the next one's start, so buckets may differ in length, as the
    /// server's days do (<see cref="ServerDay.Starts"/>).
    /// </summary>
    public async Task<StatSeries> StatsAsync(
        DateTimeOffset from,
        DateTimeOffset to,
        DateTimeOffset[] starts,
        string? deviceId,
        CancellationToken cancellationToken
    )
    {
        await FlushAsync(cancellationToken);
        return await _history.RunAsync((c, ct) => StatsAsync(c, from, to, starts, deviceId, ct), cancellationToken);
    }

    private static async Task<StatSeries> StatsAsync(
        SqliteConnection connection,
        DateTimeOffset from,
        DateTimeOffset to,
        DateTimeOffset[] starts,
        string? deviceId,
        CancellationToken cancellationToken
    )
    {
        SqliteConnection c = connection;
        CancellationToken ct = cancellationToken;

        int count = starts.Length;
        StatCounts[] sums = new StatCounts[count];
        StatCounts totals = default;

        List<StatBucketRow> rows = await HistoryCommands.SelectStatBucketsAsync(c, from, to, deviceId, ct)
            .ToListAsync(ct);
        foreach (StatBucketRow row in rows)
        {
            StatCounts counts = new(
                row.Local ?? 0,
                row.Cached ?? 0,
                row.Resolved ?? 0,
                row.Blocked ?? 0,
                row.Dropped ?? 0,
                row.NoError ?? 0,
                row.NxDomain ?? 0,
                row.ServerFailure ?? 0,
                row.Refused ?? 0
            );

            // The bucket holding the row is the last one that starts at or before it.
            int index = Array.BinarySearch(starts, row.Start);
            if (index < 0)
                index = ~index - 1;

            if (index < 0)
                continue;

            sums[index] += counts;
            totals += counts;
        }

        StatBucket[] buckets = new StatBucket[count];
        for (int i = 0; i < count; i++)
            buckets[i] = new StatBucket(starts[i], sums[i]);

        long devices = deviceId is null
            ? await HistoryCommands.SelectStatDeviceCountAsync(c, from, to, ct).SingleAsync(ct) ?? 0
            : (totals.Queries > 0 ? 1 : 0);

        return new StatSeries(buckets, totals, devices);
    }

    /// <summary>The devices that asked the most in the range, from the buckets.</summary>
    public async Task<List<DeviceTotals>> TopDevicesAsync(
        DateTimeOffset from,
        DateTimeOffset to,
        int limit,
        CancellationToken cancellationToken
    )
    {
        await FlushAsync(cancellationToken);
        List<StatDeviceRow> rows = await _history.RunAsync(
            async (c, ct) => await HistoryCommands.SelectStatDevicesAsync(c, from, to, limit, ct).ToListAsync(ct),
            cancellationToken
        );

        return [.. rows.Select(static row => new DeviceTotals(row.DeviceId, row.Queries ?? 0, row.Blocked ?? 0))];
    }

    /// <summary>The names asked for most in the range, from the query rows, so no further back than they go.</summary>
    public async Task<List<DomainTotals>> TopDomainsAsync(
        DateTimeOffset from,
        DateTimeOffset to,
        string? deviceId,
        int limit,
        CancellationToken cancellationToken
    )
    {
        await FlushAsync(cancellationToken);
        return await _history.RunAsync(
            (c, ct) => TopDomainsAsync(c, from, to, deviceId, limit, ct),
            cancellationToken
        );
    }

    private static async Task<List<DomainTotals>> TopDomainsAsync(
        SqliteConnection connection,
        DateTimeOffset from,
        DateTimeOffset to,
        string? deviceId,
        int limit,
        CancellationToken cancellationToken
    )
    {
        SqliteConnection c = connection;
        CancellationToken ct = cancellationToken;

        List<TopDomainRow> rows;
        if (deviceId is not null)
        {
            if (await IdRangeAsync(c, from, to, ct) is not (long firstId, long lastId))
                return [];

            rows = await HistoryCommands.SelectTopDomainsByDeviceAsync(c, deviceId, firstId, lastId, limit, ct)
                .ToListAsync(ct);
        }
        else
        {
            if (await DayRangesAsync(c, from, to, ct) is not DayRanges r)
                return [];

            rows = await HistoryCommands.SelectTopDomainsAsync(c, r.DaysFrom, r.DaysBefore, r.Head.First,
                r.Head.Last, r.Tail.First, r.Tail.Last, limit, ct).ToListAsync(ct);
        }

        return [.. rows.Select(static row => new DomainTotals(row.Name, row.Queries ?? 0, row.Blocked ?? 0))];
    }

    /// <summary>An inclusive range of query ids; one whose first is past its last holds none.</summary>
    private readonly record struct IdSpan(long First, long Last)
    {
        public static IdSpan None => new(1, 0);
    }

    /// <summary>
    /// A time range split for the daily sums: the whole UTC days they answer for, and the rows before and after.
    /// </summary>
    private readonly record struct DayRanges(DateTimeOffset DaysFrom, DateTimeOffset DaysBefore, IdSpan Head, IdSpan Tail);

    private const long DayMilliseconds = 24 * 60 * 60 * 1000;

    /// <summary>
    /// Splits the range, kept within the stored rows, into the whole days the daily sums cover and the rows at either
    /// end, or null when it holds no rows. The newest day counts as whole when the range reaches the newest row,
    /// since its sums are written with its rows. The oldest doesn't, since retention may have deleted some of its
    /// rows.
    /// </summary>
    private static async Task<DayRanges?> DayRangesAsync(
        SqliteConnection connection,
        DateTimeOffset from,
        DateTimeOffset to,
        CancellationToken cancellationToken
    )
    {
        QueryTimesRow times = await HistoryCommands.SelectQueryTimesAsync(connection, cancellationToken)
            .FirstAsync(cancellationToken);
        if (times is not { FirstAt: long firstAt, LastAt: long lastAt })
            return null;

        long fromMs = Math.Max(from.ToUnixTimeMilliseconds(), firstAt);
        long toMs = Math.Min(to.ToUnixTimeMilliseconds(), lastAt + 1);
        if (fromMs >= toMs)
            return null;

        long wholeFrom = (fromMs + DayMilliseconds - 1) / DayMilliseconds * DayMilliseconds;
        long wholeTo = toMs > lastAt
            ? (toMs + DayMilliseconds - 1) / DayMilliseconds * DayMilliseconds
            : toMs / DayMilliseconds * DayMilliseconds;

        if (wholeFrom >= wholeTo)
        {
            IdSpan all = await IdSpanAsync(connection, fromMs, toMs, cancellationToken);
            DateTimeOffset none = DateTimeOffset.FromUnixTimeMilliseconds(wholeFrom);
            return new DayRanges(none, none, all, IdSpan.None);
        }

        IdSpan head = await IdSpanAsync(connection, fromMs, wholeFrom, cancellationToken);
        IdSpan tail = wholeTo < toMs ? await IdSpanAsync(connection, wholeTo, toMs, cancellationToken) : IdSpan.None;
        return new DayRanges(
            DateTimeOffset.FromUnixTimeMilliseconds(wholeFrom),
            DateTimeOffset.FromUnixTimeMilliseconds(wholeTo),
            head,
            tail
        );
    }

    private static async Task<IdSpan> IdSpanAsync(
        SqliteConnection connection,
        long fromMs,
        long toMs,
        CancellationToken cancellationToken
    ) =>
        await IdRangeAsync(
            connection,
            DateTimeOffset.FromUnixTimeMilliseconds(fromMs),
            DateTimeOffset.FromUnixTimeMilliseconds(toMs),
            cancellationToken
        ) is (long first, long last)
            ? new IdSpan(first, last)
            : IdSpan.None;

    /// <summary>One day's queries for one name, and the newest of them blocked.</summary>
    private sealed class DomainDay
    {
        public long Queries;
        public long Blocked;
        public long? LastBlockedId;
    }

    private static Dictionary<(long Day, string Name), DomainDay> SumByDayAndName(List<PendingQuery> rows)
    {
        Dictionary<(long Day, string Name), DomainDay> sums = [];
        foreach (PendingQuery pending in rows)
        {
            QueryRow row = pending.Row;
            long at = row.At.ToUnixTimeMilliseconds();
            ref DomainDay? slot = ref CollectionsMarshal.GetValueRefOrAddDefault(
                sums,
                (at - (at % DayMilliseconds), row.Name),
                out _
            );

            DomainDay sum = slot ??= new DomainDay();
            sum.Queries++;
            if (row.Result == (long)QueryResult.Blocked)
            {
                sum.Blocked++;
                sum.LastBlockedId = Math.Max(sum.LastBlockedId ?? 0, row.Id);
            }
        }

        return sums;
    }

    /// <summary>The names blocked most in the range, each with what blocked it most recently.</summary>
    public async Task<List<BlockedDomainTotals>> TopBlockedDomainsAsync(
        DateTimeOffset from,
        DateTimeOffset to,
        string? deviceId,
        int limit,
        CancellationToken cancellationToken
    )
    {
        await FlushAsync(cancellationToken);
        return await _history.RunAsync(
            (c, ct) => TopBlockedDomainsAsync(c, from, to, deviceId, limit, ct),
            cancellationToken
        );
    }

    private static async Task<List<BlockedDomainTotals>> TopBlockedDomainsAsync(
        SqliteConnection connection,
        DateTimeOffset from,
        DateTimeOffset to,
        string? deviceId,
        int limit,
        CancellationToken cancellationToken
    )
    {
        SqliteConnection c = connection;
        CancellationToken ct = cancellationToken;

        // Read to a list first: a second command can't run on the connection while the first is still open.
        List<TopBlockedDomainRow> rows;
        if (deviceId is not null)
        {
            if (await IdRangeAsync(c, from, to, ct) is not (long firstId, long lastId))
                return [];

            rows = await HistoryCommands.SelectTopBlockedDomainsByDeviceAsync(c, deviceId, firstId, lastId, limit, ct)
                .ToListAsync(ct);
        }
        else
        {
            if (await DayRangesAsync(c, from, to, ct) is not DayRanges r)
                return [];

            rows = await HistoryCommands.SelectTopBlockedDomainsAsync(c, r.DaysFrom, r.DaysBefore, r.Head.First,
                r.Head.Last, r.Tail.First, r.Tail.Last, limit, ct).ToListAsync(ct);
        }

        List<BlockedDomainTotals> totals = new(rows.Count);
        foreach (TopBlockedDomainRow row in rows)
        {
            QueryBlockingRow? by = row.LastId is long id
                ? await HistoryCommands.SelectQueryBlockingAsync(c, id, ct).FirstOrDefaultAsync(ct)
                : null;

            totals.Add(
                new BlockedDomainTotals(
                    row.Name,
                    row.Queries ?? 0,
                    (BlockedBy?)by?.BlockedSource,
                    by?.BlockedListId,
                    by?.BlockedRuleId,
                    by?.BlockedRule
                )
            );
        }

        return totals;
    }

    /// <summary>How often a name and its subdomains were asked for in the range, by how many clients.</summary>
    public async Task<(long Queries, long Clients, long Blocked)> DomainAsync(
        string name,
        DateTimeOffset from,
        DateTimeOffset to,
        CancellationToken cancellationToken
    )
    {
        await FlushAsync(cancellationToken);
        return await _history.RunAsync((c, ct) => DomainAsync(c, name, from, to, ct), cancellationToken);
    }

    private static async Task<(long Queries, long Clients, long Blocked)> DomainAsync(
        SqliteConnection connection,
        string name,
        DateTimeOffset from,
        DateTimeOffset to,
        CancellationToken cancellationToken
    )
    {
        if (await IdRangeAsync(connection, from, to, cancellationToken) is not (long firstId, long lastId))
            return (0, 0, 0);

        (string nameFrom, string nameBefore) = NameRange(name);
        DomainTotalsRow row = await HistoryCommands
            .SelectDomainTotalsAsync(connection, nameFrom, nameBefore, firstId, lastId, cancellationToken)
            .SingleAsync(cancellationToken);

        return (row.Queries ?? 0, row.Clients ?? 0, row.Blocked ?? 0);
    }

    /// <summary>Each known device's queries and blocked queries since a time, by device id.</summary>
    public async Task<Dictionary<string, DeviceTotals>> DeviceTotalsAsync(
        DateTimeOffset from,
        CancellationToken cancellationToken
    )
    {
        DateTimeOffset forever = DateTimeOffset.MaxValue;
        List<DeviceTotals> totals = await TopDevicesAsync(from, forever, int.MaxValue, cancellationToken);
        return totals.ToDictionary(static total => total.DeviceId, StringComparer.Ordinal);
    }

    public async Task DeleteQueriesAsync(CancellationToken cancellationToken)
    {
        await _writing.WaitAsync(cancellationToken);
        try
        {
            lock (_gate)
                _pending = [];

            await _history.RunAsync(
                static async (c, ct) =>
                {
                    await using SqliteTransaction transaction = c.BeginTransaction();
                    await HistoryCommands.DeleteQueriesAsync(c, ct).ExecuteAsync(ct);
                    await HistoryCommands.DeleteDomainDaysAsync(c, ct).ExecuteAsync(ct);
                    await transaction.CommitAsync(ct);
                },
                cancellationToken
            );
        }
        finally
        {
            _writing.Release();
        }
    }

    public async Task DeleteStatsAsync(CancellationToken cancellationToken)
    {
        await _writing.WaitAsync(cancellationToken);
        try
        {
            lock (_gate)
                _counters = [];

            await _history.RunAsync(
                static (c, ct) => HistoryCommands.DeleteStatBucketsAsync(c, ct).ExecuteAsync(ct),
                cancellationToken
            );
        }
        finally
        {
            _writing.Release();
        }
    }

    /// <summary>Deletes the rows and buckets older than the options keep.</summary>
    public async Task DeleteOldAsync(CancellationToken cancellationToken)
    {
        HistoryOptions options = _options;
        DateTimeOffset now = _time.GetUtcNow();
        await _history.RunAsync((c, ct) => DeleteOldAsync(c, options, now, ct), cancellationToken);
    }

    private static async Task DeleteOldAsync(
        SqliteConnection connection,
        HistoryOptions options,
        DateTimeOffset now,
        CancellationToken cancellationToken
    )
    {
        if (options.QueryDays > 0)
        {
            // A day the cutoff falls inside loses its sums with its oldest rows. Top lists read that day from its
            // remaining rows, since a range is kept within the stored rows.
            DateTimeOffset cutoff = now.AddDays(-options.QueryDays);
            await using SqliteTransaction transaction = connection.BeginTransaction();
            await HistoryCommands.DeleteQueriesBeforeAsync(connection, cutoff, cancellationToken)
                .ExecuteAsync(cancellationToken);
            await HistoryCommands.DeleteDomainDaysBeforeAsync(connection, cutoff, cancellationToken)
                .ExecuteAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }

        if (options.StatDays > 0)
        {
            await HistoryCommands
                .DeleteStatBucketsBeforeAsync(connection, now.AddDays(-options.StatDays), cancellationToken)
                .ExecuteAsync(cancellationToken);
        }
    }

    /// <summary>Saves the options. They apply to queries from now on, and the next cleanup uses the new days.</summary>
    /// <exception cref="ArgumentOutOfRangeException">A count of days is negative or over <see cref="MaxDays"/>.
    /// </exception>
    public async Task SetOptionsAsync(HistoryOptions options, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(options.QueryDays);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(options.QueryDays, MaxDays);
        ArgumentOutOfRangeException.ThrowIfNegative(options.StatDays);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(options.StatDays, MaxDays);

        await _porter.RunAsync(
            async (c, ct) =>
            {
                await DataStore.UseFullSyncAsync(c, ct);
                await HistoryOptionsCommands.UpdateHistoryOptionsAsync(
                    c,
                    options.LogQueries,
                    options.QueryDays,
                    options.StatDays,
                    options.HideAddresses,
                    options.LokiUrl,
                    ct
                ).ExecuteAsync(ct);
            },
            cancellationToken
        );

        _options = options;
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
            return;

        _disposed = true;
        if (_flushTimer is not null)
            await _flushTimer.DisposeAsync();

        if (_cleanupTimer is not null)
            await _cleanupTimer.DisposeAsync();

        try
        {
            await FlushAsync(CancellationToken.None);
        }
        catch (SqliteException ex)
        {
            _log.Write("Query history could not write its last queries.", ex);
        }
    }

    /// <summary>A name's labels in reverse order with a dot after each, in lower case.</summary>
    internal static string ReverseName(string name)
    {
        if (name.Length == 0)
            return "";

        StringBuilder reversed = new(name.Length + 1);
        int end = name.Length;
        for (int i = name.Length - 1; i >= -1; i--)
        {
            if ((i == -1) || (name[i] == '.'))
            {
                reversed.Append(name, i + 1, end - i - 1).Append('.');
                end = i;
            }
        }

        return reversed.ToString();
    }

    /// <summary>
    /// The reversed names of a name and its subdomains: from its own, up to the same text with its last dot
    /// replaced by the next character.
    /// </summary>
    internal static (string From, string Before) NameRange(string name)
    {
        string from = ReverseName(name.Trim().TrimEnd('.').ToLowerInvariant());
        // The root's range is every name: nothing sorts after the last character there is.
        return from.Length == 0
            ? ("", new string(char.MaxValue, 1))
            : (from, string.Concat(from.AsSpan(0, from.Length - 1), "/"));
    }

    private static long BucketStart(DateTimeOffset at)
    {
        long ms = at.ToUnixTimeMilliseconds();
        long span = (long)BucketSpan.TotalMilliseconds;
        return ms - (ms % span);
    }

    private static QueryResult ResultOf(DnsServerResponseType type) =>
        type switch
        {
            DnsServerResponseType.Authoritative => QueryResult.Local,
            DnsServerResponseType.Cached => QueryResult.Cached,
            DnsServerResponseType.Blocked
                or DnsServerResponseType.UpstreamBlocked
                or DnsServerResponseType.UpstreamBlockedCached => QueryResult.Blocked,
            _ => QueryResult.Resolved,
        };

    /// <param name="response">Null for a dropped query.</param>
    private PendingQuery Describe(
        long id,
        AnsweredQuery query,
        DnsDatagram request,
        DnsDatagram? response,
        QueryResult result,
        string? deviceId,
        IPAddress? hidden
    )
    {
        DnsQuestionRecord question = request.Question[0];

        BlockedBy? source = null;
        BlockingVerdict verdict = default;
        if (result == QueryResult.Blocked)
        {
            if (query.ResponseType != DnsServerResponseType.Blocked)
            {
                source = BlockedBy.Upstream;
            }
            else if (query.Blocked is { Blocked: true } blocked)
            {
                verdict = blocked;
                source = blocked.Source == BlockingSource.List
                    ? BlockedBy.List
                    : (blocked.Pattern ? BlockedBy.Pattern : BlockedBy.Rule);
            }
        }

        QueryRow row = new(
            id,
            new DateTimeOffset(DateTime.SpecifyKind(query.At, DateTimeKind.Utc)),
            deviceId,
            hidden is null ? query.RemoteEP.Address.ToString() : null,
            question.Name.ToLowerInvariant(),
            (long)question.Type,
            (long)result,
            (long?)response?.RCODE,
            (long)query.Protocol,
            (long)query.Elapsed.TotalMicroseconds,
            response is null ? null : AnswerJson(response),
            (long?)source,
            verdict.ListId,
            verdict.RuleId,
            verdict.Rule,
            result is QueryResult.Resolved or QueryResult.Cached ? AnswerSource.ViaOf(response?.Metadata) : null
        );

        return new PendingQuery(row, hidden is null ? null : Hash(hidden));
    }

    /// <summary>The answer's first records as a JSON array, or null when the answer is empty.</summary>
    private static string? AnswerJson(DnsDatagram response)
    {
        IReadOnlyList<DnsResourceRecord> answer = response.Answer;
        if (answer.Count == 0)
            return null;

        AnswerWriter answerWriter = t_answerWriter ??= new AnswerWriter();
        ArrayBufferWriter<byte> buffer = answerWriter.Buffer;
        Utf8JsonWriter writer = answerWriter.Json;
        buffer.ResetWrittenCount();
        writer.Reset(buffer);

        writer.WriteStartArray();
        for (int i = 0; (i < answer.Count) && (i < MaxAnswerRecords); i++)
        {
            DnsResourceRecord record = answer[i];
            writer.WriteStartObject();
            writer.WriteString(AnswerWriter.Type, ApiDns.TypeName(record.Type));
            writer.WriteNumber(AnswerWriter.Ttl, record.TTL);
            writer.WriteString(AnswerWriter.Data, ApiDns.DataText(record.RDATA));
            writer.WriteEndObject();
        }

        writer.WriteEndArray();
        writer.Flush();
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    /// <summary>The recording thread's answer writer, kept so writing an answer allocates only its text.</summary>
    [ThreadStatic]
    private static AnswerWriter? t_answerWriter;

    /// <summary>A buffer and a JSON writer over it, reset for each answer.</summary>
    private sealed class AnswerWriter
    {
        public static readonly JsonEncodedText Type = JsonEncodedText.Encode("type");
        public static readonly JsonEncodedText Ttl = JsonEncodedText.Encode("ttl");
        public static readonly JsonEncodedText Data = JsonEncodedText.Encode("data");

        public AnswerWriter() => Json = new Utf8JsonWriter(Buffer);

        public ArrayBufferWriter<byte> Buffer { get; } = new(256);

        public Utf8JsonWriter Json { get; }
    }

    /// <summary>A keyed hash of an address: the same for one client's every row, and no use without the key.
    /// </summary>
    private byte[] Hash(IPAddress address)
    {
        Span<byte> bytes = stackalloc byte[16];
        address.TryWriteBytes(bytes, out int written);
        Span<byte> hash = stackalloc byte[HMACSHA256.HashSizeInBytes];
        HMACSHA256.HashData(_addressKey, bytes[..written], hash);
        return hash[..HashBytes].ToArray();
    }

    /// <summary>
    /// The rows a filter reads: its time range as an inclusive span of ids, and its domain, when it has one, as a
    /// range of reversed names.
    /// </summary>
    private readonly record struct QueryScope(long FirstId, long LastId, (string From, string Before)? Names);

    /// <summary>
    /// What the filter reads from <paramref name="from"/> to before <paramref name="to"/>, which may be narrower than
    /// its own time range, or null when no query falls in that range. Listing, counting, and grouping all read a
    /// filter through this.
    /// </summary>
    private static async Task<QueryScope?> ScopeAsync(
        SqliteConnection connection,
        QueryFilter filter,
        DateTimeOffset? from,
        DateTimeOffset? to,
        CancellationToken cancellationToken
    )
    {
        if (await IdRangeAsync(connection, from, to, cancellationToken) is not (long firstId, long lastId))
            return null;

        return new QueryScope(firstId, lastId, filter.Domain is string domain ? NameRange(domain) : null);
    }

    /// <summary>
    /// The ids of the queries in a time range, or null when it holds none. Ids are given out in the order queries
    /// finish, so the range of times is one range of ids.
    /// </summary>
    private static async Task<(long First, long Last)?> IdRangeAsync(
        SqliteConnection connection,
        DateTimeOffset? from,
        DateTimeOffset? to,
        CancellationToken cancellationToken
    )
    {
        long first = 1;
        if (from is DateTimeOffset start)
        {
            first = await HistoryCommands.SelectQueryIdAtOrAfterAsync(connection, start, cancellationToken)
                .FirstOrDefaultAsync(cancellationToken);
            if (first == 0)
                return null;
        }

        long last = long.MaxValue;
        if (to is DateTimeOffset end)
        {
            last = await HistoryCommands.SelectQueryIdBeforeAsync(connection, end, cancellationToken)
                .FirstOrDefaultAsync(cancellationToken);
            if (last == 0)
                return null;
        }

        return first <= last ? (first, last) : null;
    }

    private void RunOnTimer(Func<CancellationToken, Task> work)
    {
        if (_disposed)
            return;

        _ = Task.Run(
            async () =>
            {
                try
                {
                    await work(CancellationToken.None);
                }
                catch (Exception ex) when (ex is SqliteException or InvalidOperationException)
                {
                    _log.Write("Query history could not write to history.db.", ex);
                }
            }
        );
    }

    private sealed record PendingQuery(QueryRow Row, byte[]? ClientHash);

    /// <summary>One bucket's counts not yet written.</summary>
    private sealed class Counter
    {
        private long _local;
        private long _cached;
        private long _resolved;
        private long _blocked;
        private long _dropped;
        private long _noError;
        private long _nxDomain;
        private long _serverFailure;
        private long _refused;

        public StatCounts Counts =>
            new(_local, _cached, _resolved, _blocked, _dropped, _noError, _nxDomain, _serverFailure, _refused);

        /// <param name="rcode">Null for a dropped query.</param>
        public void Add(QueryResult result, DnsResponseCode? rcode)
        {
            switch (result)
            {
                case QueryResult.Dropped:
                    _dropped++;
                    return;

                case QueryResult.Local:
                    _local++;
                    break;

                case QueryResult.Cached:
                    _cached++;
                    break;

                case QueryResult.Blocked:
                    _blocked++;
                    break;

                default:
                    _resolved++;
                    break;
            }

            switch (rcode)
            {
                case DnsResponseCode.NoError:
                    _noError++;
                    break;

                case DnsResponseCode.NxDomain:
                    _nxDomain++;
                    break;

                case DnsResponseCode.ServerFailure:
                    _serverFailure++;
                    break;

                case DnsResponseCode.Refused:
                    _refused++;
                    break;
            }
        }
    }
}
