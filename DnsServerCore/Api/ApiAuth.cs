#nullable enable

using System;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using DnsServerCore.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Primitives;
using TechnitiumLibrary;

namespace DnsServerCore.Api;

/// <summary>How the server stores and names the secrets that sign a caller in.</summary>
internal static class ApiKeys
{
    private const int IdBytes = 16;

    /// <summary>The SHA-256 hash a session or token is stored under, so the stored key can't sign anyone in.</summary>
    public static string Hash(ReadOnlySpan<byte> secret)
    {
        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(secret, hash);
        return Convert.ToHexStringLower(hash);
    }

    /// <summary>
    /// The opaque ID /api/v1 shows for a stored session or token. It is derived from the stored key, which it
    /// doesn't reveal.
    /// </summary>
    public static string IdOf(UserSession session)
    {
        byte[] input = Encoding.UTF8.GetBytes("porter-id:" + session.Token);
        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(input, hash);
        return Convert.ToHexStringLower(hash[..IdBytes]);
    }
}

/// <summary>
/// /api/v1 tokens: <c>pt_</c> and 32 random bytes in lowercase base32, sent only as a bearer token and stored as
/// the SHA-256 hash of the whole string.
/// </summary>
internal static class ApiTokens
{
    public const string Prefix = "pt_";

    private const int SecretBytes = 32;
    private const int SecretChars = 52;

    // Each use updates the in-memory time and address at most this often.
    private static readonly TimeSpan UseRecordInterval = TimeSpan.FromMinutes(1);

    /// <summary>Makes a new token secret and the key it is stored under.</summary>
    public static (string Secret, string Key) Generate()
    {
        Span<byte> bytes = stackalloc byte[SecretBytes];
        RandomNumberGenerator.Fill(bytes);

        string secret = Prefix + Base32.ToBase32String(bytes, skipPadding: true).ToLowerInvariant();
        return (secret, KeyOf(secret));
    }

    /// <summary>
    /// Whether the request authenticates with a header rather than the session cookie. Such a request skips the
    /// CSRF check and never falls back to the cookie, so a page on another host can't use one to dodge the check.
    /// </summary>
    public static bool CarriesToken(HttpRequest request) => request.Headers.Authorization.Count > 0;

    /// <summary>
    /// Finds the live token the request's bearer header names, and records its use. A token that expired is deleted;
    /// one whose maker is disabled finds nothing.
    /// </summary>
    public static UserSession? Authenticate(HttpContext context, IApiHost host)
    {
        StringValues header = context.Request.Headers.Authorization;
        if ((header.Count != 1) || (header[0] is not string value))
            return null;

        const string Scheme = "Bearer ";
        if (!value.StartsWith(Scheme, StringComparison.OrdinalIgnoreCase))
            return null;

        string secret = value[Scheme.Length..].Trim();
        if (!IsWellFormed(secret))
            return null;

        AuthManager authManager = host.AuthManager;
        string key = KeyOf(secret);
        UserSession? token = authManager.GetSession(key);

        if ((token is null) || (token.Type != UserSessionType.ScopedToken) || (token.User is null))
            return null;

        if (token.HasExpired(authManager.IdleTimeoutSeconds))
        {
            authManager.DeleteSession(key);
            authManager.SaveConfigFile();
            return null;
        }

        if (token.User.Disabled)
            return null;

        if (DateTime.UtcNow - token.LastSeen >= UseRecordInterval)
        {
            token.UpdateLastSeen(host.GetClientEndPoint(context).Address, context.Request.Headers.UserAgent);
            authManager.LazySaveConfigFile();
        }

        return token;
    }

    private static string KeyOf(string secret) => ApiKeys.Hash(Encoding.ASCII.GetBytes(secret));

    private static bool IsWellFormed(string secret)
    {
        if ((secret.Length != Prefix.Length + SecretChars) || !secret.StartsWith(Prefix, StringComparison.Ordinal))
            return false;

        foreach (char c in secret.AsSpan(Prefix.Length))
        {
            if (c is not ((>= 'a' and <= 'z') or (>= '2' and <= '7')))
                return false;
        }

        return true;
    }
}

/// <summary>Who an /api/v1 request acts as: a console session or an API token.</summary>
internal static class ApiCaller
{
    private static readonly object CallerKey = new();

    /// <summary>The caller <see cref="ApiAuthFilter"/> found for this request, if any.</summary>
    public static UserSession? Current(HttpContext context) => context.Items[CallerKey] as UserSession;

    /// <summary>The caller an endpoint that needs one ran with.</summary>
    /// <exception cref="InvalidOperationException">The endpoint allows anonymous calls and had none.</exception>
    public static UserSession Require(HttpContext context) =>
        Current(context) ?? throw new InvalidOperationException("An endpoint that needs a caller ran without one.");

    public static void Set(HttpContext context, UserSession caller) => context.Items[CallerKey] = caller;
}

/// <summary>Marks an endpoint an API token may not call, such as one that changes who has access.</summary>
internal sealed record ConsoleSessionRequired;

/// <summary>Marks an endpoint whose requests leave the session's idle timer alone, such as the live stream.</summary>
internal sealed record IdleTimerUntouched;

internal static class ApiAuthExtensions
{
    public static TBuilder RequireConsoleSession<TBuilder>(this TBuilder builder)
        where TBuilder : IEndpointConventionBuilder => builder.WithMetadata(new ConsoleSessionRequired());

    public static TBuilder LeaveIdleTimer<TBuilder>(this TBuilder builder)
        where TBuilder : IEndpointConventionBuilder => builder.WithMetadata(new IdleTimerUntouched());
}

/// <summary>
/// Finds the caller: the bearer token when the request carries an Authorization header, otherwise the session
/// cookie. Answers 401 for an endpoint that needs a caller when there is none, and 403 when an API token calls an
/// endpoint only a console session may. Endpoints marked AllowAnonymous run without a caller.
/// </summary>
internal sealed class ApiAuthFilter : IEndpointFilter
{
    private readonly IApiHost _host;

    public ApiAuthFilter(IApiHost host)
    {
        _host = host;
    }

    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        HttpContext httpContext = context.HttpContext;
        EndpointMetadataCollection? metadata = httpContext.GetEndpoint()?.Metadata;

        UserSession? caller = ApiTokens.CarriesToken(httpContext.Request)
            ? ApiTokens.Authenticate(httpContext, _host)
            : ConsoleSessions.Authenticate(
                httpContext,
                _host,
                markSeen: metadata?.GetMetadata<IdleTimerUntouched>() is null
            );

        if (caller is null)
        {
            if (metadata?.GetMetadata<IAllowAnonymous>() is null)
                return ApiProblem.Unauthenticated();
        }
        else
        {
            bool sessionRequired = metadata?.GetMetadata<ConsoleSessionRequired>() is not null;
            if (sessionRequired && (caller.Type != UserSessionType.Console))
                return ApiProblem.SessionRequired();

            ApiCaller.Set(httpContext, caller);
        }

        return await next(context);
    }
}
