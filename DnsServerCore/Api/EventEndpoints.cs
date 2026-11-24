#nullable enable

using System;
using System.Threading;
using System.Threading.Tasks;
using DnsServerCore.Auth;
using DnsServerCore.History;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Primitives;

namespace DnsServerCore.Api;

/// <summary>
/// The live stream at /api/v1/events, as Server-Sent Events. A stream wakes only for an event, a keep-alive comment
/// every 15 seconds, or its session's idle deadline, and closes once its session or token ends. Reading it doesn't
/// reset the idle timer.
/// </summary>
internal sealed class EventEndpoints
{
    public const string NoticesTopic = "notices";

    /// <summary>Changes to blocking's pause, for the network or a device. Needs blocking: view.</summary>
    public const string PauseTopic = "pause";

    /// <summary>Each query as it is answered, as GET /queries lists it. Needs logs: view.</summary>
    public const string QueriesTopic = "queries";

    private static readonly TimeSpan KeepAliveInterval = TimeSpan.FromSeconds(15);

    private readonly IApiHost _host;

    private EventEndpoints(IApiHost host)
    {
        _host = host;
    }

    public static void Map(RouteGroupBuilder api, IApiHost host)
    {
        EventEndpoints endpoints = new(host);
        api.MapGet("/events", endpoints.StreamAsync).LeaveIdleTimer();
    }

    private async Task<IResult> StreamAsync(HttpContext context, CancellationToken cancellationToken)
    {
        UserSession caller = ApiCaller.Require(context);

        StringValues topics = context.Request.Query["topics"];
        if (topics.Count > 1)
            return ApiProblem.BadRequest("Send the topics once, comma-separated.");

        bool notices = false;
        bool pause = false;
        bool queries = false;
        foreach (string topic in (topics.Count == 0 ? NoticesTopic : topics[0] ?? "").Split(','))
        {
            switch (topic.Trim())
            {
                case NoticesTopic:
                    notices = true;
                    break;

                case PauseTopic:
                    pause = true;
                    break;

                case QueriesTopic:
                    queries = true;
                    break;

                default:
                    return ApiProblem.BadRequest("Unknown topic: '" + topic.Trim() + "'.");
            }
        }

        if (pause && !_host.AuthManager.IsPermitted(PermissionSection.Blocking, caller, PermissionFlag.View))
            return ApiProblem.Forbidden(PermissionSection.Blocking, PermissionFlag.View);

        if (queries && !_host.AuthManager.IsPermitted(PermissionSection.Logs, caller, PermissionFlag.View))
            return ApiProblem.Forbidden(PermissionSection.Logs, PermissionFlag.View);

        // The stream takes GET /queries' filters, less the time range, and the server applies them.
        QueryFilter? filter = queries ? QueryFilters.Read(context.Request.Query) : null;

        using EventSubscription subscription = _host.Events.Subscribe(caller, notices, pause, filter);

        HttpResponse response = context.Response;
        response.StatusCode = StatusCodes.Status200OK;
        response.ContentType = "text/event-stream";
        response.Headers["X-Accel-Buffering"] = "no";
        context.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();

        try
        {
            await response.WriteAsync(": connected\n\n", cancellationToken);
            await response.Body.FlushAsync(cancellationToken);

            while (await WaitAsync(subscription, cancellationToken))
            {
                bool wrote = false;

                while (subscription.Events.TryRead(out StreamEvent streamEvent))
                {
                    string id = streamEvent.Id is null ? "" : "id: " + streamEvent.Id + "\n";
                    await response.WriteAsync(
                        id + "event: " + streamEvent.Name + "\ndata: " + streamEvent.Data + "\n\n",
                        cancellationToken
                    );
                    wrote = true;
                }

                // The client fell behind and events were dropped, so it reads again what it may have missed.
                if (subscription.TakeGap() is DateTime since)
                {
                    await response.WriteAsync(
                        "event: gap\ndata: {\"since\":\"" + ApiJson.FormatTimestamp(since) + "\"}\n\n",
                        cancellationToken
                    );
                    wrote = true;
                }

                if (!wrote)
                    await response.WriteAsync(": keep-alive\n\n", cancellationToken);

                await response.Body.FlushAsync(cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The client went away.
        }

        return Results.Empty;
    }

    /// <summary>
    /// Waits for an event, the next keep-alive, or the session's idle deadline.
    /// </summary>
    /// <returns>False once the stream should close.</returns>
    private async Task<bool> WaitAsync(EventSubscription subscription, CancellationToken cancellationToken)
    {
        UserSession caller = subscription.Caller;
        AuthManager authManager = _host.AuthManager;
        TimeSpan wait = KeepAliveInterval;

        if (caller.Type == UserSessionType.Console)
        {
            TimeSpan untilIdle = caller.LastSeen.AddSeconds(authManager.IdleTimeoutSeconds) - DateTime.UtcNow;
            if (untilIdle < wait)
                wait = untilIdle > TimeSpan.Zero ? untilIdle : TimeSpan.FromMilliseconds(1);
        }

        using (CancellationTokenSource timer = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            subscription.Ended
        ))
        {
            timer.CancelAfter(wait);

            try
            {
                await subscription.Events.WaitToReadAsync(timer.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // A timeout or the session ending; the checks below tell which.
            }
        }

        cancellationToken.ThrowIfCancellationRequested();

        return !subscription.Ended.IsCancellationRequested
            && ReferenceEquals(authManager.GetSession(caller.Token), caller)
            && !caller.HasExpired(authManager.IdleTimeoutSeconds)
            && caller.User is { Disabled: false };
    }
}
