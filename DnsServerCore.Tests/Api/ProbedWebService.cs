using System;
using System.Threading.Tasks;
using DnsServerCore.Api;
using DnsServerCore.Auth;
using DnsServerCore.Tests.Auth;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Xunit;

namespace DnsServerCore.Tests.Api;

/// <summary>
/// A running web service with probe endpoints in the /api/v1 group, behind the group's filters: one that throws,
/// one that names no permission, and a group in the settings section, which the Everyone group holds no flag on.
/// </summary>
public sealed class ProbedWebService : IAsyncLifetime
{
    /// <summary>The message of the exception the throwing probe raises, which must never reach a response.</summary>
    public const string SecretMessage = "secret engine detail from /var/lib/porter";

    private WebServiceHarness? _harness;

    internal WebServiceHarness Harness => _harness ?? throw new InvalidOperationException("Not initialized.");

    public async ValueTask InitializeAsync()
    {
        _harness = await WebServiceHarness.StartAsync(configureApi: MapProbes);
    }

    public async ValueTask DisposeAsync()
    {
        if (_harness is not null)
            await _harness.DisposeAsync();
    }

    private static void MapProbes(RouteGroupBuilder api)
    {
        RouteGroupBuilder probes = api.MapGroup("/probes");

        probes.MapGet("/throws", static IResult () => throw new InvalidOperationException(SecretMessage))
            .AllowAnonymous();

        // Says nothing about who may call it, so the route scan has one endpoint it must find.
        probes.MapGet("/unmarked", static () => TypedResults.NoContent());

        RouteGroupBuilder settings = probes.MapGroup("/settings").RequireSection(PermissionSection.Settings);
        settings.MapGet("", static () => TypedResults.NoContent());
        settings.MapPost("", static () => TypedResults.NoContent());
        settings.MapDelete("", static () => TypedResults.NoContent());
        settings.MapPost("/view", static () => TypedResults.NoContent())
            .RequirePermission(PermissionSection.Settings, PermissionFlag.View);
    }
}
