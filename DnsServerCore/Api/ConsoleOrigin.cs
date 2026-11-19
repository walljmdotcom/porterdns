#nullable enable

using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Primitives;

namespace DnsServerCore.Api;

/// <summary>
/// The CSRF check. SameSite=Lax keeps the cookie off cross-site POSTs, but "home" isn't a public suffix, so every
/// *.home host is same-site to the console. Requiring an Origin equal to the console's own stops a page on another
/// home host from acting with the user's cookie.
/// </summary>
internal static class ConsoleOrigin
{
    public static bool IsStateChanging(string method) =>
        HttpMethods.IsPost(method) || HttpMethods.IsPut(method) || HttpMethods.IsPatch(method)
        || HttpMethods.IsDelete(method);

    /// <summary>
    /// Whether the Origin header names the scheme, host, and port the browser used to reach the console, taken from
    /// X-Forwarded-Proto and X-Forwarded-Host when a trusted proxy sent the request.
    /// </summary>
    public static bool Matches(HttpContext context, IApiHost host)
    {
        HttpRequest request = context.Request;

        StringValues origins = request.Headers.Origin;
        if ((origins.Count != 1) || !Uri.TryCreate(origins[0], UriKind.Absolute, out Uri? origin))
            return false;

        string scheme = request.Scheme;
        HostString authority = request.Host;

        if (host.IsTrustedProxy(context.Connection.RemoteIpAddress))
        {
            if (FirstValue(request.Headers["X-Forwarded-Proto"]) is string forwardedScheme)
                scheme = forwardedScheme;

            if (FirstValue(request.Headers["X-Forwarded-Host"]) is string forwardedHost)
                authority = new HostString(forwardedHost);
        }

        if (!authority.HasValue || !string.Equals(origin.Scheme, scheme, StringComparison.OrdinalIgnoreCase))
            return false;

        if (!string.Equals(origin.Host, authority.Host, StringComparison.OrdinalIgnoreCase))
            return false;

        int expectedPort = authority.Port ?? DefaultPort(scheme);
        return (expectedPort > 0) && (origin.Port == expectedPort) && (origin.PathAndQuery == "/");
    }

    private static int DefaultPort(string scheme)
    {
        if (string.Equals(scheme, "https", StringComparison.OrdinalIgnoreCase))
            return 443;

        if (string.Equals(scheme, "http", StringComparison.OrdinalIgnoreCase))
            return 80;

        return -1;
    }

    /// <summary>The first entry of a header a chain of proxies may have appended to, trimmed.</summary>
    private static string? FirstValue(StringValues values)
    {
        string? value = values.Count == 0 ? null : values[0];
        if (string.IsNullOrWhiteSpace(value))
            return null;

        int comma = value.IndexOf(',', StringComparison.Ordinal);
        return (comma < 0 ? value : value[..comma]).Trim();
    }
}

/// <summary>
/// Answers 403 csrf-rejected to a POST, PUT, PATCH, or DELETE whose Origin isn't the console's, signed in or not,
/// so a page on another host can't sign the browser in either. GETs change nothing and pass, and so does a request
/// with an Authorization header, which a browser never adds by itself and which makes the cookie go unread.
/// </summary>
internal sealed class CsrfOriginFilter : IEndpointFilter
{
    private readonly IApiHost _host;

    public CsrfOriginFilter(IApiHost host)
    {
        _host = host;
    }

    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        HttpContext httpContext = context.HttpContext;
        HttpRequest request = httpContext.Request;

        if (ConsoleOrigin.IsStateChanging(request.Method) && !ApiTokens.CarriesToken(request)
            && !ConsoleOrigin.Matches(httpContext, _host))
        {
            return ApiProblem.CsrfRejected();
        }

        return await next(context);
    }
}
