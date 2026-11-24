#nullable enable

using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace DnsServerCore.Api;

/// <summary>
/// The /api/v1 route group. Its filters run for every endpoint in it, in order: errors become problem responses,
/// state-changing requests without a token pass the CSRF Origin check, the caller (an API token or the console
/// session) is read and required unless the endpoint allows anonymous calls, and the endpoint's section permission
/// is checked against what the caller holds.
/// </summary>
internal static class ApiV1
{
    public const string Prefix = "/api/v1";

    public static bool IsApiV1Path(PathString path) => path.StartsWithSegments(Prefix);

    public static RouteGroupBuilder Map(IEndpointRouteBuilder routes, IApiHost host)
    {
        RouteGroupBuilder api = routes.MapGroup(Prefix);

        api.AddEndpointFilter(new ApiErrorFilter(host));
        api.AddEndpointFilter(new CsrfOriginFilter(host));
        api.AddEndpointFilter(new ApiAuthFilter(host));
        api.AddEndpointFilter(new SectionPermissionFilter(host.AuthManager));

        AuthEndpoints.Map(api, host);
        MeEndpoints.Map(api, host);
        TokenEndpoints.Map(api, host);
        SessionEndpoints.Map(api, host);
        UserEndpoints.Map(api, host);
        GroupEndpoints.Map(api, host);
        PermissionEndpoints.Map(api, host);
        SignInSettingsEndpoints.Map(api, host);
        SettingsEndpoints.Map(api, host);
        BackupEndpoints.Map(api, host);
        MetricsEndpoints.Map(api, host);
        EventEndpoints.Map(api, host);
        AppEndpoints.Map(api, host);
        ServerLogEndpoints.Map(api, host);
        SystemEndpoints.Map(api, host);
        LookupEndpoints.Map(api, host);
        CacheEndpoints.Map(api, host);
        ZoneEndpoints.Map(api, host);
        DeviceEndpoints.Map(api, host);
        VendorRegistryEndpoints.Map(api, host);
        DhcpEndpoints.Map(api, host);
        BlockingEndpoints.Map(api, host);
        QueryEndpoints.Map(api, host);
        StatsEndpoints.Map(api, host);

        // Without the explicit catch-all, a path ending in a file name would reach the old API's fallback.
        api.MapFallback("{*path}", static () => ApiProblem.NotFound()).AllowAnonymous();

        return api;
    }

    /// <summary>
    /// Writes the 500 for an exception nothing else handled, after logging it. The response says when it happened,
    /// never what.
    /// </summary>
    public static Task WriteUnhandledAsync(HttpContext context, IApiHost host, Exception exception)
    {
        DateTime at = DateTime.UtcNow;
        host.Log.Write(
            host.GetClientEndPoint(context),
            "Unhandled error at " + ApiJson.FormatTimestamp(at) + " in " + context.Request.Method + " "
            + context.Request.Path,
            exception
        );

        if (context.Response.HasStarted)
        {
            context.Abort();
            return Task.CompletedTask;
        }

        // Drops whatever the failed request had set, such as a session cookie.
        context.Response.Clear();
        return ApiProblem.Internal(at).ExecuteAsync(context);
    }
}

/// <summary>Turns what an endpoint throws into a problem response, and keeps every response out of caches.</summary>
internal sealed class ApiErrorFilter : IEndpointFilter
{
    private readonly IApiHost _host;

    public ApiErrorFilter(IApiHost host)
    {
        _host = host;
    }

    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        HttpContext httpContext = context.HttpContext;
        httpContext.Response.Headers.CacheControl = "no-store";

        try
        {
            return await next(context);
        }
        catch (ApiProblemException ex)
        {
            return ex.Problem;
        }
        catch (BadHttpRequestException ex)
        {
            return ex.StatusCode == StatusCodes.Status413PayloadTooLarge
                ? ApiProblem.TooLarge()
                : ApiProblem.BadRequest("The request couldn't be read.");
        }
        catch (OperationCanceledException) when (httpContext.RequestAborted.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            await ApiV1.WriteUnhandledAsync(httpContext, _host, ex);
            return Results.Empty;
        }
    }
}
