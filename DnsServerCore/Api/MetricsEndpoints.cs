#nullable enable

using System;
using System.Globalization;
using System.Text;
using DnsServerCore.Auth;
using DnsServerCore.Dns;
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

    public static string Write(DateTime startedAt, StatsManager stats)
    {
        StringBuilder text = new(512);

        text.Append("# HELP uptime_seconds Uptime of the DNS Server in seconds\n");
        text.Append("# TYPE uptime_seconds gauge\n");
        Value(text, "uptime_seconds", Convert.ToUInt64((DateTime.UtcNow - startedAt).TotalSeconds));

        text.Append("# HELP start_time Start time of the DNS Server since epoch (milliseconds)\n");
        text.Append("# TYPE start_time gauge\n");
        Value(text, "start_time", Convert.ToUInt64((startedAt - DateTime.UnixEpoch).TotalMilliseconds));

        Counter(text, "queries_total", stats.TotalQueries);
        Counter(text, "no_error_total", stats.TotalNoError);
        Counter(text, "server_failure_total", stats.TotalServerFailure);
        Counter(text, "nx_domain_total", stats.TotalNxDomain);
        Counter(text, "refused_total", stats.TotalRefused);
        Counter(text, "authoritative_total", stats.TotalAuthoritative);
        Counter(text, "recursive_total", stats.TotalRecursive);
        Counter(text, "cached_total", stats.TotalCached);
        Counter(text, "blocked_total", stats.TotalBlocked);
        Counter(text, "dropped_total", stats.TotalDropped);
        Counter(text, "clients_total", stats.TotalClients);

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

    private static string Write(IApiHost host) => PrometheusMetrics.Write(host.StartedAt, host.Stats);
}
