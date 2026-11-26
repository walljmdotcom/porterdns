#nullable enable

using System;
using System.Globalization;
using System.Text;
using DnsServerCore.Auth;
using DnsServerCore.History;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace DnsServerCore.Api;

/// <summary>
/// The Prometheus text Grafana scrapes, with the names and format of upstream's /api/dashboard/metrics/text, so a
/// scrape moved to /api/v1/metrics reads the same series.
/// </summary>
internal static class PrometheusMetrics
{
    public const string ContentType = "text/plain; version=0.0.4";

    public static string Write(DateTime startedAt, QueryTotals totals)
    {
        StringBuilder text = new(512);

        text.Append("# HELP uptime_seconds Uptime of the DNS Server in seconds\n");
        text.Append("# TYPE uptime_seconds gauge\n");
        Value(text, "uptime_seconds", Convert.ToUInt64((DateTime.UtcNow - startedAt).TotalSeconds));

        text.Append("# HELP start_time Start time of the DNS Server since epoch (milliseconds)\n");
        text.Append("# TYPE start_time gauge\n");
        Value(text, "start_time", Convert.ToUInt64((startedAt - DateTime.UnixEpoch).TotalMilliseconds));

        Counter(text, "queries_total", totals.Queries);
        Counter(text, "no_error_total", totals.NoError);
        Counter(text, "server_failure_total", totals.ServerFailure);
        Counter(text, "nx_domain_total", totals.NxDomain);
        Counter(text, "refused_total", totals.Refused);
        Counter(text, "authoritative_total", totals.Authoritative);
        Counter(text, "recursive_total", totals.Recursive);
        Counter(text, "cached_total", totals.Cached);
        Counter(text, "blocked_total", totals.Blocked);
        Counter(text, "dropped_total", totals.Dropped);
        Counter(text, "clients_total", totals.Clients);

        return text.ToString();
    }

    private static void Counter(StringBuilder text, string name, long value)
    {
        text.Append("# TYPE ").Append(name).Append(" counter\n");
        Value(text, name, value);
    }

    private static void Value<T>(StringBuilder text, string name, T value)
        where T : IFormattable =>
        text.Append(name).Append(' ').Append(value.ToString(null, CultureInfo.InvariantCulture)).Append('\n');
}

/// <summary>/api/v1/metrics, in the dashboard section, from a session or a token.</summary>
internal static class MetricsEndpoints
{
    public static void Map(RouteGroupBuilder api, IApiHost host)
    {
        api.MapGet("/metrics", () => TypedResults.Text(Write(host), PrometheusMetrics.ContentType))
            .RequireSection(PermissionSection.Dashboard);
    }

    private static string Write(IApiHost host) => PrometheusMetrics.Write(host.StartedAt, host.History.Totals);
}
