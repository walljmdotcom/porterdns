#nullable enable

using System;
using System.Diagnostics;
using System.Net;
using DnsServerCore.ApplicationCommon;
using DnsServerCore.Blocking;
using TechnitiumLibrary.Net.Dns;

namespace DnsServerCore.Dns;

/// <summary>
/// What the server notes about one request while it answers it: when it arrived, and what blocked it. It rides in
/// the request's <see cref="DnsDatagram.Tag"/>, which nothing else uses on a request and a clone carries along.
/// </summary>
internal sealed class QueryTrace
{
    private readonly long _started = Stopwatch.GetTimestamp();

    /// <summary>The list or rule that blocked the request, or no match.</summary>
    public BlockingVerdict Blocked { get; set; }

    public TimeSpan Elapsed => Stopwatch.GetElapsedTime(_started);
}

/// <summary>A query the server has finished with, as the answered-query thread hands it on.</summary>
/// <param name="Request">Null for a request the rate limit dropped, or one dropped before it was read.</param>
/// <param name="Response">Null when the server sent no answer.</param>
/// <param name="Elapsed">Zero when nobody was listening as the request arrived.</param>
internal readonly record struct AnsweredQuery(
    DateTime At,
    DnsDatagram? Request,
    IPEndPoint RemoteEP,
    DnsTransportProtocol Protocol,
    DnsDatagram? Response,
    DnsServerResponseType ResponseType,
    TimeSpan Elapsed
)
{
    /// <summary>What the core blocking said when it blocked this query, or no match.</summary>
    public BlockingVerdict Blocked => Request?.Tag is QueryTrace trace ? trace.Blocked : BlockingVerdict.NoMatch;
}

internal delegate void AnsweredQueryHandler(AnsweredQuery query);

public sealed partial class DnsServer
{
    /// <summary>
    /// Told each query once it is answered or dropped, on the answered-query thread and in the order they finished. The
    /// query history listens here. A handler must not block.
    /// </summary>
    internal AnsweredQueryHandler? QueryAnswered { get; set; }

    /// <summary>
    /// Rebinding protection, set by the web service once porter.db is open. Null in a server without it, which then
    /// filters nothing.
    /// </summary>
    internal Rebinding.RebindingProtection? Rebinding { get; set; }

    /// <summary>
    /// Whether every query is also written into the server log, as upstream's "log all queries" did. The query
    /// history is apart from this, and is the place to look a query up.
    /// </summary>
    internal bool LogQueriesToServerLog
    {
        get => _queryLog is not null;
        set => _queryLog = value ? _log : null;
    }

    /// <summary>Starts a request's trace when something is listening for answered queries.</summary>
    private void TraceRequest(DnsDatagram request)
    {
        if ((QueryAnswered is not null) && (request.Tag is null))
            request.Tag = new QueryTrace();
    }
}
