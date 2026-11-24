#nullable enable

using System;
using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using DnsServerCore.Auth;
using DnsServerCore.History;

namespace DnsServerCore.Api;

internal enum NoticeLevel : byte
{
    Info,
    Warning,
    Error,
}

/// <summary>Something that happened on the server, for the console's toasts.</summary>
/// <param name="Link">A console path that shows more, or null.</param>
internal sealed record NoticeEvent(NoticeLevel Level, string Message, string? Link);

/// <summary>One event as the live stream writes it: its name, its JSON data, and its id when it has one.</summary>
/// <param name="Id">A query's id in the log; null for events that are not rows of anything.</param>
internal readonly record struct StreamEvent(string Name, string Data, string? Id = null);

/// <summary>
/// The live stream's subscribers. Publishing hands each subscriber that may see an event its own copy; a subscriber
/// whose session or token ends is told to close.
/// </summary>
internal sealed class ApiEvents
{
    private readonly AuthManager _authManager;
    private readonly ConcurrentDictionary<EventSubscription, byte> _subscriptions = new();

    public ApiEvents(AuthManager authManager)
    {
        _authManager = authManager;
        authManager.SessionEnded += End;
    }

    /// <summary>How many streams are open.</summary>
    public int Count => _subscriptions.Count;

    /// <param name="notices">Whether the stream asked for notices.</param>
    /// <param name="pause">Whether the stream asked for changes to blocking's pause.</param>
    /// <param name="queries">The queries the stream asked to hear as they are answered; null for none.</param>
    public EventSubscription Subscribe(
        UserSession caller,
        bool notices = true,
        bool pause = false,
        QueryFilter? queries = null
    )
    {
        EventSubscription subscription = new(this, caller, notices, pause, queries);
        _subscriptions.TryAdd(subscription, 0);
        return subscription;
    }

    /// <summary>
    /// Sends a query just answered to every stream that asked for queries, whose filter it passes, and whose caller
    /// may view the logs. Nothing is described unless a stream takes it, so an idle console costs a query nothing.
    /// </summary>
    /// <param name="describe">Turns the row into what GET /queries answers for it.</param>
    public void PublishQuery(QueryRow row, Func<QueryRow, QueryResponse> describe)
    {
        if (_subscriptions.IsEmpty)
            return;

        StreamEvent? streamEvent = null;
        foreach (EventSubscription subscription in _subscriptions.Keys)
        {
            if (
                (subscription.Queries is not QueryFilter filter)
                || !QueryFilters.Matches(filter, row)
                || !_authManager.IsPermitted(PermissionSection.Logs, subscription.Caller, PermissionFlag.View)
            )
            {
                continue;
            }

            streamEvent ??= new StreamEvent(
                "query",
                JsonSerializer.Serialize(describe(row), ApiJson.TypeInfo<QueryResponse>()),
                row.Id.ToString(System.Globalization.CultureInfo.InvariantCulture)
            );
            subscription.Offer(streamEvent.Value);
        }
    }

    /// <summary>
    /// Sends a notice to every stream whose caller may view <paramref name="section"/>, checked as it is sent.
    /// </summary>
    public void PublishNotice(PermissionSection section, NoticeEvent notice)
    {
        string data = JsonSerializer.Serialize(notice, ApiJson.TypeInfo<NoticeEvent>());
        StreamEvent streamEvent = new("notice", data);

        foreach (EventSubscription subscription in _subscriptions.Keys)
        {
            if (subscription.Notices && _authManager.IsPermitted(section, subscription.Caller, PermissionFlag.View))
                subscription.Offer(streamEvent);
        }
    }

    /// <summary>
    /// Sends blocking's pause, as GET /blocking/pause answers it, to every stream that asked for the pause topic and
    /// whose caller may view blocking.
    /// </summary>
    public void PublishPause(BlockingPauseResponse pause)
    {
        string data = JsonSerializer.Serialize(pause, ApiJson.TypeInfo<BlockingPauseResponse>());
        StreamEvent streamEvent = new("pause", data);

        foreach (EventSubscription subscription in _subscriptions.Keys)
        {
            if (
                subscription.Pause
                && _authManager.IsPermitted(PermissionSection.Blocking, subscription.Caller, PermissionFlag.View)
            )
            {
                subscription.Offer(streamEvent);
            }
        }
    }

    internal void Remove(EventSubscription subscription) => _subscriptions.TryRemove(subscription, out _);

    private void End(UserSession session)
    {
        foreach (EventSubscription subscription in _subscriptions.Keys)
        {
            if (ReferenceEquals(subscription.Caller, session))
                subscription.End();
        }
    }
}

/// <summary>One open stream: the events waiting for it, and a signal that its caller signed out.</summary>
internal sealed class EventSubscription : IDisposable
{
    /// <summary>Events past this many waiting are dropped rather than held for a stalled client.</summary>
    public const int Capacity = 1000;

    private readonly ApiEvents _owner;
    private readonly Channel<StreamEvent> _events;
    private readonly CancellationTokenSource _ended = new();
    private long _droppedSinceTicks;

    public EventSubscription(ApiEvents owner, UserSession caller, bool notices, bool pause, QueryFilter? queries)
    {
        _events = Channel.CreateBounded<StreamEvent>(
            new BoundedChannelOptions(Capacity)
            {
                FullMode = BoundedChannelFullMode.DropWrite,
                SingleReader = true,
            },
            // Only the first drop's time is kept: everything after it is missing too, until the gap is reported.
            _ => Interlocked.CompareExchange(ref _droppedSinceTicks, DateTime.UtcNow.Ticks, 0)
        );
        _owner = owner;
        Caller = caller;
        Notices = notices;
        Pause = pause;
        Queries = queries;
    }

    /// <summary>The queries the stream asked to hear; null when it didn't ask for the queries topic.</summary>
    public QueryFilter? Queries { get; }

    public UserSession Caller { get; }

    /// <summary>The stream asked for the notices topic.</summary>
    public bool Notices { get; }

    /// <summary>The stream asked for the pause topic.</summary>
    public bool Pause { get; }

    public ChannelReader<StreamEvent> Events => _events.Reader;

    /// <summary>Canceled when the caller's session or token ends.</summary>
    public CancellationToken Ended => _ended.Token;

    public void Offer(StreamEvent streamEvent) => _events.Writer.TryWrite(streamEvent);

    /// <summary>
    /// When the stream first dropped an event since this was last asked, or null when it has dropped none. The
    /// stream tells its client, which reads again what it may have missed.
    /// </summary>
    public DateTime? TakeGap()
    {
        long ticks = Interlocked.Exchange(ref _droppedSinceTicks, 0);
        return ticks == 0 ? null : new DateTime(ticks, DateTimeKind.Utc);
    }

    /// <remarks>
    /// Runs inside the auth manager's removal of the session, so the stream's own work happens on another thread.
    /// </remarks>
    public void End() => _ = _ended.CancelAsync();

    public void Dispose() => _owner.Remove(this);
}
