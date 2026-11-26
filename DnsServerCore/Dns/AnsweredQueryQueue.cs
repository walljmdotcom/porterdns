#nullable enable

using System;
using System.Net;
using System.Threading;
using System.Threading.Channels;
using DnsServerCore.ApplicationCommon;
using TechnitiumLibrary.Net.Dns;

namespace DnsServerCore.Dns;

/// <summary>
/// The queries the server has finished with, handed on in the order they finished, off the path that answers them.
/// For each one a thread of its own counts the client's rate and tells <see cref="DnsServer.QueryAnswered"/>.
/// </summary>
internal sealed class AnsweredQueryQueue
{
    private readonly DnsServer _server;
    private readonly LogManager _log;
    private readonly Channel<Item> _channel =
        Channel.CreateUnbounded<Item>(new UnboundedChannelOptions { SingleReader = true });

    private long _handled;

    public AnsweredQueryQueue(DnsServer server, LogManager log)
    {
        _server = server;
        _log = log;

        Thread consumer = new(Consume) { Name = "AnsweredQueries", IsBackground = true };
        consumer.Start();
    }

    /// <summary>Each client's queries per minute, which the rate limit samples.</summary>
    public ClientQueryRates Rates { get; } = new();

    /// <summary>
    /// How many queued queries the thread is done with, handed on or failed, so a test can wait for the ones it
    /// queued.
    /// </summary>
    internal long Handled => Interlocked.Read(ref _handled);

    /// <param name="request">Null for a request the rate limit dropped, or one dropped before it was read.</param>
    /// <param name="response">Null when the server sent no answer.</param>
    public void Enqueue(
        DnsDatagram? request,
        IPEndPoint remoteEP,
        DnsTransportProtocol protocol,
        DnsDatagram? response,
        bool rateLimited
    ) =>
        _channel.Writer.TryWrite(
            new Item(
                DateTime.UtcNow,
                request?.Tag is QueryTrace trace ? trace.Elapsed : TimeSpan.Zero,
                request,
                remoteEP,
                protocol,
                response,
                rateLimited
            )
        );

    /// <summary>Takes no more queries. The thread hands on those already queued and ends.</summary>
    public void Complete() => _channel.Writer.TryComplete();

    private async void Consume()
    {
        try
        {
            await foreach (Item item in _channel.Reader.ReadAllAsync())
                Handle(item);
        }
        catch (Exception ex)
        {
            _log.Write(ex);
        }
    }

    /// <summary>Hands one query on. A failure is logged and the thread goes on to the next query.</summary>
    private void Handle(Item item)
    {
        try
        {
            HandOn(item);
        }
        catch (Exception ex)
        {
            _log.Write(ex);
        }
        finally
        {
            Interlocked.Increment(ref _handled);
        }
    }

    private void HandOn(Item item)
    {
        DnsServerResponseType responseType = item.Response switch
        {
            null => DnsServerResponseType.Dropped,
            { Tag: DnsServerResponseType type } => type,
            _ => DnsServerResponseType.Recursive,
        };

        if ((item.Response is not null) || item.RateLimited)
            Rates.Add(item.At, item.RemoteEP.Address, item.Protocol);

        AnsweredQuery query = new(
            item.At,
            item.Request,
            item.RemoteEP,
            item.Protocol,
            item.Response,
            responseType,
            item.Elapsed
        );

        _server.StatsManager.Count(query, item.RateLimited);
        _server.QueryAnswered?.Invoke(query);
    }

    /// <param name="Elapsed">How long the answer took, read as the item is queued, since it waits there after.</param>
    private readonly record struct Item(
        DateTime At,
        TimeSpan Elapsed,
        DnsDatagram? Request,
        IPEndPoint RemoteEP,
        DnsTransportProtocol Protocol,
        DnsDatagram? Response,
        bool RateLimited
    );
}
