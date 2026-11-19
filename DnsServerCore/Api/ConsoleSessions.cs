#nullable enable

using System;
using System.Buffers.Text;
using System.Net;
using System.Security.Cryptography;
using DnsServerCore.Auth;
using Microsoft.AspNetCore.Http;

namespace DnsServerCore.Api;

/// <summary>
/// Console sign-in state: a random 256-bit ID in an httpOnly cookie, and a server-side session stored under the
/// ID's SHA-256 hash. Permissions are read from the user at each request, not kept in the session.
/// </summary>
internal static class ConsoleSessions
{
    /// <summary>
    /// The __Host- prefix makes browsers require Secure and Path=/ and refuse a Domain, so no other host sets it.
    /// </summary>
    public const string CookieName = "__Host-porter-session";

    private const int IdBytes = 32;
    private const int IdChars = 43;

    /// <summary>
    /// Always Secure, so the console needs HTTPS (browsers treat localhost as secure). Lax rather than Strict,
    /// because the cookie set on Keycloak's cross-site POST to /sso/callback must go with the redirect after it.
    /// </summary>
    private static CookieOptions CookieOptions() =>
        new()
        {
            HttpOnly = true,
            Secure = true,
            SameSite = SameSiteMode.Lax,
            Path = "/",
            IsEssential = true,
        };

    /// <summary>Starts a session with a new ID and sets its cookie on the response.</summary>
    public static UserSession Start(
        HttpContext context,
        AuthManager authManager,
        User user,
        ConsoleSignInMethod signInMethod,
        IPAddress clientAddress
    )
    {
        Span<byte> id = stackalloc byte[IdBytes];
        RandomNumberGenerator.Fill(id);

        UserSession session = authManager.CreateConsoleSession(
            ApiKeys.Hash(id),
            user,
            signInMethod,
            clientAddress,
            context.Request.Headers.UserAgent
        );

        context.Response.Cookies.Append(CookieName, Base64Url.EncodeToString(id), CookieOptions());
        return session;
    }

    public static void ClearCookie(HttpContext context) => context.Response.Cookies.Delete(CookieName, CookieOptions());

    /// <summary>
    /// Finds the live console session the request's cookie names and, when <paramref name="markSeen"/> is set, marks
    /// it seen, which resets its idle timer. A session idle past the timeout is deleted and its cookie cleared.
    /// </summary>
    public static UserSession? Authenticate(HttpContext context, IApiHost host, bool markSeen)
    {
        string? cookie = context.Request.Cookies[CookieName];
        if (cookie is null)
            return null;

        Span<byte> id = stackalloc byte[IdBytes];
        if ((cookie.Length != IdChars) || !Base64Url.TryDecodeFromChars(cookie, id, out int written)
            || (written != IdBytes))
        {
            ClearCookie(context);
            return null;
        }

        AuthManager authManager = host.AuthManager;
        string key = ApiKeys.Hash(id);
        UserSession? session = authManager.GetSession(key);

        if ((session is null) || (session.Type != UserSessionType.Console) || (session.User is null))
        {
            ClearCookie(context);
            return null;
        }

        if (session.HasExpired(authManager.IdleTimeoutSeconds))
        {
            authManager.DeleteSession(key);
            authManager.SaveConfigFile();
            ClearCookie(context);
            return null;
        }

        if (session.User.Disabled)
            return null;

        if (markSeen)
        {
            session.UpdateLastSeen(host.GetClientEndPoint(context).Address, context.Request.Headers.UserAgent);
            authManager.LazySaveConfigFile();
        }

        return session;
    }
}
