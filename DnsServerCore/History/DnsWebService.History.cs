#nullable enable

using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using DnsServerCore.Api;
using DnsServerCore.Data;
using DnsServerCore.History;
using DnsServerCore.Statistics;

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
    /// Imports upstream's stat files the first time, opens the query history, and has the DNS server report every
    /// finished query to it. A history.db that fails here is moved aside for a fresh one, once: DNS matters more than
    /// the query log. A failure reading porter.db, or one on the fresh file, fails the start.
    /// </summary>
    private async Task StartHistoryAsync(DataStore data)
    {
        HistoryOptionsRow options = await QueryHistory.ReadOptionsAsync(data.Porter, CancellationToken.None);
        try
        {
            _history = await OpenHistoryAsync(data, options);
        }
        catch (Exception ex) when (data.HistoryReset is null)
        {
            await data.ReplaceHistoryAsync(ex, CancellationToken.None);
            LogHistoryReset(data);
            _history = await OpenHistoryAsync(data, options);
        }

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

    private async Task<QueryHistory> OpenHistoryAsync(DataStore data, HistoryOptionsRow options)
    {
        // A stat file it can't read is logged and skipped.
        await StatFileImport.ImportOnceAsync(data.History, _configFolder, _log, CancellationToken.None);

        return await QueryHistory.OpenAsync(
            data.History,
            data.Porter,
            options,
            _log,
            // The device registry opens after DNS starts. Until then a client is no known device.
            address => _deviceRegistry?.IdOfAddress(address),
            TimeProvider.System,
            CancellationToken.None
        );
    }

    /// <summary>Says which history.db was moved aside and why. Call it once the log has its settings.</summary>
    private void LogHistoryReset(DataStore data)
    {
        if (data.HistoryReset is not HistoryReset reset)
            return;

        _log.Write(
            "history.db failed, so it was moved to '" + reset.MovedTo + "' and a fresh one started. DNS is "
            + "unaffected. The query log and statistics before now are in the moved file.",
            reset.Cause
        );
    }

    /// <summary>
    /// Offers a query just recorded to the live streams. Runs on the answered-query thread, one query at a time. The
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
        _dnsServer?.QueryAnswered = null;

        if (_history is not null)
            await _history.DisposeAsync();

        _history = null;

        _log.EntryWritten = null;
        if (_loki is not null)
            await _loki.DisposeAsync();

        _loki = null;
    }
}
