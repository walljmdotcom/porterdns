#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DnsServerCore.Auth;
using DnsServerCore.History;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace DnsServerCore.Api;

/// <param name="Date">The server's date a day bucket covers; null for the shorter buckets.</param>
internal sealed record StatsBucketResponse(
    DateTime Start,
    DateOnly? Date,
    long Local,
    long Cached,
    long Resolved,
    long Blocked
);

/// <param name="Queries">Every query, the dropped ones included.</param>
/// <param name="Devices">Known devices that asked anything.</param>
internal sealed record StatsTotalsResponse(
    long Queries,
    long Devices,
    long Local,
    long Cached,
    long Resolved,
    long Blocked
);

/// <param name="Dropped">Queries that got no answer.</param>
internal sealed record StatsRcodesResponse(long NoError, long NxDomain, long ServerFailure, long Refused, long Dropped);

internal sealed record StatsPreviousResponse(StatsTotalsResponse Totals, StatsRcodesResponse Rcodes);

/// <param name="From">The start of the span counted, as given or as <c>days</c> worked it out.</param>
/// <param name="To">The end of the span counted.</param>
/// <param name="Previous">The equal span just before <c>from</c>.</param>
internal sealed record StatsResponse(
    DateTime From,
    DateTime To,
    IReadOnlyList<StatsBucketResponse> Buckets,
    StatsTotalsResponse Totals,
    StatsRcodesResponse Rcodes,
    StatsPreviousResponse Previous
);

/// <summary>One row of a top list: a name or a device, by kind.</summary>
/// <param name="Blocked">How many of the queries were blocked; null in the list of blocked names.</param>
/// <param name="BlockedBy">What blocked the name most recently, in the list of blocked names.</param>
internal sealed record StatsTopItem(
    string? Name,
    QueryDeviceResponse? Device,
    long Queries,
    long? Blocked,
    QueryBlockedResponse? BlockedBy
);

/// <param name="Devices">How many clients asked for the name or a name under it.</param>
internal sealed record StatsDomainResponse(long Queries, long Devices, long Blocked);

/// <summary>
/// /api/v1/stats: the counts behind the charts, the names and devices that lead them, and one name's totals. The
/// counts come from the 15-minute buckets, and the names from the query rows, so names go back only as far as query
/// history is kept. Day buckets, and the span <c>days</c> names, follow the server's day (<see cref="ServerDay"/>).
/// </summary>
internal sealed class StatsEndpoints
{
    private const int DefaultTop = 10;
    private const int MaxTop = 100;

    /// <summary>Each bucket size, and the longest span it may be asked over.</summary>
    private static readonly (string Name, TimeSpan Span, TimeSpan MaxRange)[] Buckets =
    [
        ("15m", TimeSpan.FromMinutes(15), TimeSpan.FromDays(7)),
        ("1h", TimeSpan.FromHours(1), TimeSpan.FromDays(90)),
        ("1d", TimeSpan.FromDays(1), TimeSpan.FromDays(QueryHistory.MaxDays)),
    ];

    private readonly IApiHost _host;

    private StatsEndpoints(IApiHost host)
    {
        _host = host;
    }

    public static void Map(RouteGroupBuilder api, IApiHost host)
    {
        StatsEndpoints endpoints = new(host);
        RouteGroupBuilder stats = api.MapGroup("/stats").RequireSection(PermissionSection.Dashboard);

        stats.MapGet("", endpoints.GetAsync);
        stats.MapGet("/top", endpoints.TopAsync);
        stats.MapGet("/domains/{name}", endpoints.DomainAsync);
        stats.MapDelete("", endpoints.DeleteAsync);
    }

    private async Task<IResult> GetAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        (DateTimeOffset from, DateTimeOffset to, int? days) = Range(request.Query, _host.Clock);
        TimeSpan range = to - from;

        // A span of whole days is measured in days, so a daylight-saving change in it doesn't push it past a limit.
        TimeSpan length = days is int count ? TimeSpan.FromDays(count) : range;

        (string Name, TimeSpan Span, TimeSpan MaxRange) bucket;
        if (ApiQuery.Single(request.Query, "bucket") is string bucketText)
        {
            int index = Array.FindIndex(Buckets, entry => entry.Name == bucketText);
            if (index < 0)
                return ApiProblem.BadRequest("bucket must be 15m, 1h, or 1d.");

            bucket = Buckets[index];
        }
        else
        {
            // The smallest bucket the span allows.
            bucket = Array.Find(Buckets, entry => length <= entry.MaxRange);
        }

        if ((bucket.Name is null) || (length > bucket.MaxRange))
        {
            return ApiProblem.BadRequest(
                "That span is too long: 15m buckets cover up to 7 days, 1h up to 90 days, and 1d up to "
                + QueryHistory.MaxDays + " days."
            );
        }

        string? device = ApiQuery.Single(request.Query, "device");
        QueryHistory history = _host.History;
        TimeZoneInfo zone = _host.Clock.LocalTimeZone;
        bool byDay = bucket.Name == "1d";
        StatSeries series = byDay
            ? await history.StatsAsync(from, to, ServerDay.Starts(from, to, zone), device, cancellationToken)
            : await history.StatsAsync(from, to, bucket.Span, device, cancellationToken);
        StatSeries previous = await history.StatsAsync(from - range, from, range, device, cancellationToken);

        return ApiJson.Ok(
            new StatsResponse(
                from.UtcDateTime,
                to.UtcDateTime,
                [
                    .. series.Buckets.Select(
                        b => new StatsBucketResponse(
                            b.Start.UtcDateTime,
                            byDay ? ServerDay.DateOf(b.Start, zone) : null,
                            b.Counts.Local,
                            b.Counts.Cached,
                            b.Counts.Resolved,
                            b.Counts.Blocked
                        )
                    ),
                ],
                Totals(series),
                Rcodes(series.Totals),
                new StatsPreviousResponse(Totals(previous), Rcodes(previous.Totals))
            )
        );
    }

    private async Task<IResult> TopAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        (DateTimeOffset from, DateTimeOffset to, _) = Range(request.Query, _host.Clock);
        string? device = ApiQuery.Single(request.Query, "device");

        int limit = DefaultTop;
        if (ApiQuery.Single(request.Query, "limit") is string limitText
            && (!int.TryParse(limitText, NumberStyles.None, CultureInfo.InvariantCulture, out limit)
                || (limit < 1) || (limit > MaxTop)))
        {
            return ApiProblem.BadRequest("limit must be a whole number from 1 to " + MaxTop + ".");
        }

        QueryHistory history = _host.History;
        QueryDescriber describer = new(_host);
        List<StatsTopItem> items;

        switch (ApiQuery.Single(request.Query, "kind"))
        {
            case "domains":
                items =
                [
                    .. (await history.TopDomainsAsync(from, to, device, limit, cancellationToken))
                        .Select(static top => new StatsTopItem(top.Name, null, top.Queries, top.Blocked, null)),
                ];
                break;

            case "blockedDomains":
                items =
                [
                    .. (await history.TopBlockedDomainsAsync(from, to, device, limit, cancellationToken))
                        .Select(
                            top => new StatsTopItem(
                                top.Name,
                                null,
                                top.Queries,
                                null,
                                describer.Blocked(top.Source, top.ListId, top.RuleId, top.Rule)
                            )
                        ),
                ];
                break;

            case "devices":
                if (device is not null)
                    return ApiProblem.BadRequest("device doesn't apply to the list of devices.");

                items =
                [
                    .. (await history.TopDevicesAsync(from, to, limit, cancellationToken))
                        .Select(
                            top => new StatsTopItem(
                                null,
                                describer.Device(top.DeviceId),
                                top.Queries,
                                top.Blocked,
                                null
                            )
                        ),
                ];
                break;

            default:
                return ApiProblem.BadRequest("kind must be blockedDomains, domains, or devices.");
        }

        return ApiJson.Ok(new ItemsResponse<StatsTopItem>(items));
    }

    private async Task<IResult> DomainAsync(string name, HttpRequest request, CancellationToken cancellationToken)
    {
        if (!ApiDomainName.TryNormalize(name, out string domain))
            return ApiProblem.BadRequest("That isn't a domain name.");

        (DateTimeOffset from, DateTimeOffset to, _) = Range(request.Query, _host.Clock);
        (long queries, long clients, long blocked) = await _host.History.DomainAsync(
            domain,
            from,
            to,
            cancellationToken
        );

        return ApiJson.Ok(new StatsDomainResponse(queries, clients, blocked));
    }

    /// <summary>Deletes the 15-minute counts and the older per-minute and daily statistics.</summary>
    private async Task<IResult> DeleteAsync(HttpContext context, CancellationToken cancellationToken)
    {
        await _host.History.DeleteStatsAsync(cancellationToken);
        await _host.DnsServer.StatsManager.DeleteAllStatsAsync();
        _host.Log.Write(
            _host.GetClientEndPoint(context),
            "[" + ApiCaller.Require(context).User.Username + "] All statistics were deleted."
        );

        return TypedResults.NoContent();
    }

    /// <summary>
    /// The span asked for: <c>days</c>, the server's last that many days with today the last, or <c>from</c> and
    /// <c>to</c>, which default to the last 24 hours ending now. <c>Days</c> is null unless <c>days</c> was given.
    /// </summary>
    private static (DateTimeOffset From, DateTimeOffset To, int? Days) Range(IQueryCollection query, TimeProvider clock)
    {
        if (ApiQuery.Single(query, "days") is string daysText)
        {
            if (query.ContainsKey("from") || query.ContainsKey("to"))
                throw new ApiProblemException(ApiProblem.BadRequest("days can't be given with from or to."));

            if (!int.TryParse(daysText, NumberStyles.None, CultureInfo.InvariantCulture, out int days)
                || (days < 1) || (days > QueryHistory.MaxDays))
            {
                throw new ApiProblemException(
                    ApiProblem.BadRequest("days must be a whole number from 1 to " + QueryHistory.MaxDays + ".")
                );
            }

            (DateTimeOffset start, DateTimeOffset end) =
                ServerDay.LastDays(days, clock.GetUtcNow(), clock.LocalTimeZone);
            return (start, end, days);
        }

        DateTimeOffset to = QueryFilters.Time(query, "to") ?? clock.GetUtcNow();
        DateTimeOffset from = QueryFilters.Time(query, "from") ?? to.AddDays(-1);
        if (from >= to)
            throw new ApiProblemException(ApiProblem.BadRequest("from must be before to."));

        return (from, to, null);
    }

    private static StatsTotalsResponse Totals(StatSeries series)
    {
        StatCounts totals = series.Totals;
        return new StatsTotalsResponse(
            totals.Queries,
            series.Devices,
            totals.Local,
            totals.Cached,
            totals.Resolved,
            totals.Blocked
        );
    }

    private static StatsRcodesResponse Rcodes(StatCounts totals) =>
        new(totals.NoError, totals.NxDomain, totals.ServerFailure, totals.Refused, totals.Dropped);
}
