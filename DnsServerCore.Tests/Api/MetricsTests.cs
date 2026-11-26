using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading.Tasks;
using DnsServerCore.Api;
using DnsServerCore.History;
using DnsServerCore.Tests.Auth;
using Xunit;

namespace DnsServerCore.Tests.Api;

/// <summary>/api/v1/metrics, the Prometheus text Grafana scrapes.</summary>
public sealed class MetricsTests : IClassFixture<RunningWebService>
{
    private readonly WebServiceHarness _web;

    public MetricsTests(RunningWebService running)
    {
        _web = running.Harness;
    }

    [Fact]
    public async Task TheEndpoint_GivesPrometheusText()
    {
        string session = await _web.WebSignInAsync(await _web.CreateUserAsync("metrics-viewer"));
        (_, string token) = await _web.CreateApiTokenAsync(session, new { dashboard = WebServiceHarness.Flags(true) });

        (string type, string text) = await GetAsync("api/v1/metrics", token);

        Assert.Equal("text/plain; version=0.0.4", type);
        Assert.Matches("(?m)^uptime_seconds [0-9]+$", text);
        Assert.Matches("(?m)^start_time [0-9]+$", text);

        foreach (string counter in (string[])
            [
                "queries_total", "no_error_total", "server_failure_total", "nx_domain_total", "refused_total",
                "authoritative_total", "recursive_total", "cached_total", "blocked_total", "dropped_total",
                "clients_total",
            ])
        {
            Assert.Contains("# TYPE " + counter + " counter\n" + counter + " ", text, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void EachCounter_IsWrittenUnderUpstreamsName()
    {
        QueryTotals totals = new(11, 12, 13, 14, 15, 16, 17, 18, 19, 20, 21);

        string text = PrometheusMetrics.Write(DateTime.UtcNow, totals);

        Assert.Equal(
            [
                "queries_total 11", "no_error_total 12", "server_failure_total 13", "nx_domain_total 14",
                "refused_total 15", "authoritative_total 16", "recursive_total 17", "cached_total 18",
                "blocked_total 19", "dropped_total 20", "clients_total 21",
            ],
            text.Split('\n')
                .Where(static line => !line.StartsWith('#') && line.Contains("_total ", StringComparison.Ordinal))
        );
    }

    [Fact]
    public async Task Metrics_NeedDashboardView_FromASessionOrAToken()
    {
        string session = await _web.WebSignInAsync(await _web.CreateUserAsync("metrics-session"));
        (_, string noDashboard) = await _web.CreateApiTokenAsync(session, new { logs = WebServiceHarness.Flags(true) });

        (await _web.V1Async(HttpMethod.Get, "metrics", session: session)).Expect(HttpStatusCode.OK);
        (await _web.V1Async(HttpMethod.Get, "metrics")).Expect(HttpStatusCode.Unauthorized, "unauthenticated");
        (await _web.V1WithTokenAsync(HttpMethod.Get, "metrics", noDashboard))
            .Expect(HttpStatusCode.Forbidden, "forbidden");
    }

    private async Task<(string ContentType, string Text)> GetAsync(string path, string token)
    {
        using HttpClient client = new() { BaseAddress = _web.BaseAddress };
        using HttpRequestMessage request = new(HttpMethod.Get, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

        using HttpResponseMessage response = await client.SendAsync(request, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        return (
            response.Content.Headers.ContentType?.ToString() ?? "",
            await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)
        );
    }
}
