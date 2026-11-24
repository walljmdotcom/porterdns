#nullable enable

using System;
using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using DnsServerCore.Auth;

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

/// <summary>One event as the live stream writes it: its name and its JSON data.</summary>
internal readonly record struct StreamEvent(string Name, string Data);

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
    public EventSubscription Subscribe(UserSession caller, bool notices = true, bool pause = false)
    {
        EventSubscription subscription = new(this, caller, notices, pause);
        _subscriptions.TryAdd(subscription, 0);
        return subscription;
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
    private readonly Channel<StreamEvent> _events = Channel.CreateBounded<StreamEvent>(
        new BoundedChannelOptions(Capacity)
        {
            FullMode = BoundedChannelFullMode.DropWrite,
            SingleReader = true,
        }
    );

    private readonly CancellationTokenSource _ended = new();

    public EventSubscription(ApiEvents owner, UserSession caller, bool notices, bool pause)
    {
        _owner = owner;
        Caller = caller;
        Notices = notices;
        Pause = pause;
    }

    public UserSession Caller { get; }

    /// <summary>The stream asked for the notices topic.</summary>
    public bool Notices { get; }

    /// <summary>The stream asked for the pause topic.</summary>
    public bool Pause { get; }

    public ChannelReader<StreamEvent> Events => _events.Reader;

    /// <summary>Canceled when the caller's session or token ends.</summary>
    public CancellationToken Ended => _ended.Token;

    public void Offer(StreamEvent streamEvent) => _events.Writer.TryWrite(streamEvent);

    /// <remarks>
    /// Runs inside the auth manager's removal of the session, so the stream's own work happens on another thread.
    /// </remarks>
    public void End() => _ = _ended.CancelAsync();

    public void Dispose() => _owner.Remove(this);
}
