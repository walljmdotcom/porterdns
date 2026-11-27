using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using DnsServerCore.Api;
using DnsServerCore.Tests.Auth;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Xunit;

namespace DnsServerCore.Tests.Api;

/// <summary>
/// Every /api/v1 route that can change a zone or a DHCP scope runs <see cref="SaveChangesFilter"/>, since no handler
/// saves for itself, and one that doesn't would report success and lose its change at the next restart.
/// </summary>
public sealed class SaveChangesRouteTests
{
    private static readonly string[] Prefixes = [ApiV1.Prefix + "/zones", ApiV1.Prefix + "/dhcp"];

    // Routes under those paths that change no zone or scope, with what they change instead.
    private static readonly string[] Exempt =
    [
        "PUT /api/v1/zones/{name}/permissions/", // a zone's grants, which AuthManager saves before it answers
    ];

    /// <summary>A route mapped outside the zones group is the miss the scan must find.</summary>
    [Fact]
    public async Task EveryChangingRouteUnderZonesAndDhcp_SavesItsChanges()
    {
        await using WebServiceHarness web = await WebServiceHarness.StartAsync(
            configureApi: static api => api.MapPost("/zones/{name}/unsaved", static () => Results.NoContent())
        );

        List<string> scanned = [];
        List<string> unsaved = [];
        foreach (RouteEndpoint endpoint in web.Endpoints.OfType<RouteEndpoint>())
        {
            string pattern = endpoint.RoutePattern.RawText ?? "";
            if (!Prefixes.Any(prefix => pattern.StartsWith(prefix, StringComparison.Ordinal)))
                continue;

            IReadOnlyList<string> methods = endpoint.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods ?? ["ANY"];
            if (methods.All(static method => HttpMethods.IsGet(method) || HttpMethods.IsHead(method)))
                continue;

            string route = string.Join(",", methods) + " " + pattern;
            scanned.Add(route);
            if ((endpoint.Metadata.GetMetadata<SavesChanges>() is null) && !Exempt.Contains(route))
                unsaved.Add(route);
        }

        Assert.Contains("POST /api/v1/zones/{name}/records", scanned);
        Assert.Contains("PUT /api/v1/dhcp/scopes/{name}", scanned);
        Assert.Equal(["POST /api/v1/zones/{name}/unsaved"], unsaved);
    }
}
