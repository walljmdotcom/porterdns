#nullable enable

using System;
using System.Threading;
using System.Threading.Tasks;
using DnsServerCore.History;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace DnsServerCore.Api;

/// <param name="Enabled">Whether each answered query is kept as a row.</param>
/// <param name="RetentionDays">Days a query is kept.</param>
/// <param name="HideAddresses">Store a hash in place of each client's address and device.</param>
internal sealed record QueryHistorySettingsResponse(bool Enabled, int RetentionDays, bool HideAddresses);

/// <param name="RetentionDays">Days a day's log file is kept; 0 keeps them all.</param>
/// <param name="Folder">Relative to the config folder unless absolute.</param>
/// <param name="LocalTime">Write times in the server's time zone, not UTC.</param>
/// <param name="LogQueries">Also write every query into the server log, apart from query history.</param>
internal sealed record ServerLogSettingsResponse(int RetentionDays, string Folder, bool LocalTime, bool LogQueries);

/// <param name="Url">The Loki push address the server log is also sent to; empty sends it nowhere.</param>
internal sealed record LokiSettingsResponse(string Url);

/// <param name="StatsRetentionDays">Days the charts' counts are kept; null keeps them forever.</param>
internal sealed record LoggingSettingsResponse(
    QueryHistorySettingsResponse QueryHistory,
    int? StatsRetentionDays,
    ServerLogSettingsResponse ServerLog,
    LokiSettingsResponse Loki
);

internal sealed record QueryHistorySettingsRequest(bool? Enabled, long? RetentionDays, bool? HideAddresses);

internal sealed record ServerLogSettingsRequest(long? RetentionDays, string? Folder, bool? LocalTime, bool? LogQueries);

internal sealed record LokiSettingsRequest(string? Url);

internal sealed record LoggingSettingsRequest(
    QueryHistorySettingsRequest? QueryHistory,
    long? StatsRetentionDays,
    ServerLogSettingsRequest? ServerLog,
    LokiSettingsRequest? Loki
);

/// <summary>
/// /api/v1/settings/logging: what history.db keeps and for how long, and where the server log goes. A change to
/// query history applies to queries from then on, and never rewrites rows already stored.
/// </summary>
internal sealed class LoggingSettingsEndpoints
{
    private const int MaxUrlChars = 2048;
    private const int MaxFolderChars = 255;

    private readonly SettingsStore _store;

    private LoggingSettingsEndpoints(SettingsStore store)
    {
        _store = store;
    }

    public static void Map(RouteGroupBuilder settings, SettingsStore store)
    {
        LoggingSettingsEndpoints endpoints = new(store);
        settings.MapGet("/logging", endpoints.Get);
        settings.MapPut("/logging", endpoints.ReplaceAsync);
    }

    private IResult Get() => ApiJson.Ok(Describe());

    private async Task<IResult> ReplaceAsync(HttpContext context, CancellationToken cancellationToken)
    {
        LoggingSettingsRequest body = await ApiJson.ReadBodyAsync<LoggingSettingsRequest>(
            context.Request,
            cancellationToken
        );

        await _store.Gate.WaitAsync(cancellationToken);
        try
        {
            FieldErrors errors = new();

            QueryHistorySettingsRequest? history = body.QueryHistory;
            bool enabled = errors.Flag(history?.Enabled, "queryHistory.enabled");
            const int maxDays = QueryHistory.MaxDays;
            long queryDays = errors.Number(history?.RetentionDays, "queryHistory.retentionDays", 1, maxDays);
            bool hideAddresses = errors.Flag(history?.HideAddresses, "queryHistory.hideAddresses");

            // Null keeps the charts forever, which the options store as 0 days.
            long statDays = body.StatsRetentionDays is null
                ? 0
                : errors.Number(body.StatsRetentionDays, "statsRetentionDays", 1, QueryHistory.MaxDays);

            ServerLogSettingsRequest? log = body.ServerLog;
            long logDays = errors.Number(log?.RetentionDays, "serverLog.retentionDays", 0, QueryHistory.MaxDays);
            bool localTime = errors.Flag(log?.LocalTime, "serverLog.localTime");
            bool logQueries = errors.Flag(log?.LogQueries, "serverLog.logQueries");
            string folder = log?.Folder?.Trim() ?? "";
            if (log?.Folder is null)
                errors.Add("serverLog.folder", FieldErrors.Required);
            else if ((folder.Length == 0) || (folder.Length > MaxFolderChars) || folder.Contains('\0'))
                errors.Add("serverLog.folder", "Must be a folder path of at most " + MaxFolderChars + " characters.");

            string lokiUrl = body.Loki?.Url?.Trim() ?? "";
            if (body.Loki?.Url is null)
            {
                errors.Add("loki.url", FieldErrors.Required);
            }
            else if ((lokiUrl.Length > 0)
                && ((lokiUrl.Length > MaxUrlChars)
                    || !Uri.TryCreate(lokiUrl, UriKind.Absolute, out Uri? address)
                    || ((address.Scheme != Uri.UriSchemeHttp) && (address.Scheme != Uri.UriSchemeHttps))))
            {
                errors.Add("loki.url", "Must be an http or https address, or empty to send the log nowhere.");
            }

            if (errors.Any)
                return errors.ToProblem();

            LogManager serverLog = _store.Host.Log;
            try
            {
                serverLog.LogFolder = folder;
            }
            catch (Exception ex) when (ex is ArgumentException or System.IO.IOException or UnauthorizedAccessException)
            {
                errors.Add("serverLog.folder", "The server can't write its log there: " + ex.Message);
                return errors.ToProblem();
            }

            serverLog.MaxLogFileDays = (int)logDays;
            serverLog.UseLocalTime = localTime;
            _store.Server.LogQueriesToServerLog = logQueries;

            HistoryOptions options = new(enabled, (int)queryDays, (int)statDays, hideAddresses, lokiUrl);
            await _store.Host.History.SetOptionsAsync(options, cancellationToken);

            await _store.SavedAsync(context, "Logging");
            return ApiJson.Ok(Describe());
        }
        finally
        {
            _store.Gate.Release();
        }
    }

    private LoggingSettingsResponse Describe()
    {
        HistoryOptions options = _store.Host.History.Options;
        LogManager serverLog = _store.Host.Log;

        return new LoggingSettingsResponse(
            new QueryHistorySettingsResponse(options.LogQueries, options.QueryDays, options.HideAddresses),
            options.StatDays == 0 ? null : options.StatDays,
            new ServerLogSettingsResponse(
                serverLog.MaxLogFileDays,
                serverLog.LogFolder,
                serverLog.UseLocalTime,
                _store.Server.LogQueriesToServerLog
            ),
            new LokiSettingsResponse(options.LokiUrl)
        );
    }
}
