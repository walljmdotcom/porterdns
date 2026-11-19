using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading.Tasks;
using DnsServerCore.Tests.Auth;
using Xunit;

namespace DnsServerCore.Tests.Api;

/// <summary>
/// /api/v1/metrics, which Grafana moves to from /api/dashboard/metrics/text. Both must give the same Prometheus text.
/// </summary>
public sealed class MetricsTests : IClassFixture<RunningWebService>
{
    private readonly WebServiceHarness _web;

    public MetricsTests(RunningWebService running)
    {
        _web = running.Harness;
    }

    [Fact]
    public async Task TheNewEndpoint_GivesTheOldEndpointsText()
    {
        string session = await _web.ConsoleSignInAsync(await _web.CreateUserAsync("metrics-viewer"));
        (_, string token) = await _web.CreateApiTokenAsync(session, new { dashboard = WebServiceHarness.Flags(true) });

        (string oldType, string oldText) = await GetAsync("api/dashboard/metrics/text", await _web.AdminTokenAsync());
        (string newType, string newText) = await GetAsync("api/v1/metrics", token);

        Assert.Equal("text/plain; version=0.0.4", oldType);
        Assert.Equal(oldType, newType);
        Assert.Equal(WithoutUptime(oldText), WithoutUptime(newText));
        Assert.Matches("(?m)^uptime_seconds [0-9]+$", newText);
        Assert.Matches("(?m)^start_time [0-9]+$", newText);

        foreach (string counter in (string[])
            [
                "queries_total", "no_error_total", "server_failure_total", "nx_domain_total", "refused_total",
                "authoritative_total", "recursive_total", "cached_total", "blocked_total", "dropped_total",
                "clients_total",
            ])
        {
            Assert.Contains("# TYPE " + counter + " counter\n" + counter + " ", newText, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Metrics_NeedDashboardView_FromASessionOrAToken()
    {
        string session = await _web.ConsoleSignInAsync(await _web.CreateUserAsync("metrics-session"));
        (_, string noDashboard) = await _web.CreateApiTokenAsync(session, new { logs = WebServiceHarness.Flags(true) });

        (await _web.V1Async(HttpMethod.Get, "metrics", session: session)).Expect(HttpStatusCode.OK);
        (await _web.V1Async(HttpMethod.Get, "metrics")).Expect(HttpStatusCode.Unauthorized, "unauthenticated");
        (await _web.V1WithTokenAsync(HttpMethod.Get, "metrics", noDashboard))
            .Expect(HttpStatusCode.Forbidden, "forbidden");
    }

    /// <summary>The uptime line is the only one that moves between two reads a moment apart.</summary>
    private static string WithoutUptime(string text) =>
        string.Join(
            '\n',
            text.Split('\n').Where(static line => !line.StartsWith("uptime_seconds ", StringComparison.Ordinal))
        );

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
