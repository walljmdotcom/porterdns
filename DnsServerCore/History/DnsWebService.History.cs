#nullable enable

using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using DnsServerCore.Api;
using DnsServerCore.Data;
using DnsServerCore.History;

namespace DnsServerCore;

public sealed partial class DnsWebService
{
    private const long StreamNamesGoodForMs = 5000;

    private QueryHistory? _history;
    private LokiShipper? _loki;
    private QueryDescriber? _streamDescriber;
    private long _streamDescriberMadeAt;

    /// <summary>What requests to Loki go through. Tests set a handler that reaches no network.</summary>
    internal Func<HttpMessageHandler>? LokiHttpHandler { get; set; }

    /// <summary>The shipper of the server log to Loki, once the service has started.</summary>
    internal LokiShipper? Loki => _loki;

    QueryHistory IApiHost.History =>
        _history ?? throw new InvalidOperationException("Query history starts with the service.");

    /// <summary>
    /// Opens the query history and has the DNS server report every finished query to it. Call it after the older
    /// statistics open, since the first start copies them into the buckets.
    /// </summary>
    private async Task StartHistoryAsync(DataStore data)
    {
        _history = await QueryHistory.OpenAsync(
            data.History,
            data.Porter,
            _log,
            // The device registry opens after DNS starts. Until then a client is no known device.
            address => _deviceRegistry?.IdOfAddress(address),
            TimeProvider.System,
            CancellationToken.None
        );

        _history.Logged += PublishQuery;
        _dnsServer.QueryAnswered = _history.Record;
        _history.Start();

        QueryHistory history = _history;
        _loki = new LokiShipper(
            () => history.Options.LokiUrl,
            () => _dnsServer.ServerDomain,
            LokiHttpHandler?.Invoke() ?? new SocketsHttpHandler(),
            _log,
            TimeProvider.System
        );
        _log.EntryWritten = _loki.Add;
        _loki.Start();
    }

    /// <summary>
    /// Offers a query just recorded to the live streams. Runs on the statistics thread, one query at a time. The
    /// names a row's ids stand for are read at most every few seconds, and only while a stream is taking queries.
    /// </summary>
    private void PublishQuery(QueryRow row) =>
        _apiEvents.PublishQuery(
            row,
            query =>
            {
                long now = Environment.TickCount64;
                if ((_streamDescriber is null) || (now - _streamDescriberMadeAt > StreamNamesGoodForMs))
                {
                    _streamDescriber = new QueryDescriber(this);
                    _streamDescriberMadeAt = now;
                }

                return _streamDescriber.Describe(query);
            }
        );

    /// <summary>Writes the queries still waiting. Call it after the DNS server stops, so its last are in.</summary>
    private async Task StopHistoryAsync()
    {
        if (_dnsServer is not null)
            _dnsServer.QueryAnswered = null;

        if (_history is not null)
            await _history.DisposeAsync();

        _history = null;

        _log.EntryWritten = null;
        if (_loki is not null)
            await _loki.DisposeAsync();

        _loki = null;
    }
}
