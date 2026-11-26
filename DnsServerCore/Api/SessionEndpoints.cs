#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using DnsServerCore.Auth;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace DnsServerCore.Api;

internal enum ApiSignInMethod : byte
{
    Keycloak,
    Local,
}

internal sealed record SessionResponse(
    string Id,
    string User,
    ApiSignInMethod Method,
    DateTime CreatedAt,
    DateTime LastSeenAt,
    string? Address,
    string? UserAgent,
    bool Current
);

/// <summary>
/// Web UI sessions under /api/v1/sessions. Each needs only a caller for their own sessions; everyone's take
/// administration: view to list and administration: delete to sign out. Old-API sessions aren't listed.
/// </summary>
internal sealed class SessionEndpoints
{
    private readonly IApiHost _host;

    private SessionEndpoints(IApiHost host)
    {
        _host = host;
    }

    public static void Map(RouteGroupBuilder api, IApiHost host)
    {
        SessionEndpoints endpoints = new(host);
        RouteGroupBuilder sessions = api.MapGroup("/sessions").AllowAnySignedInCaller();

        sessions.MapGet("", endpoints.List);
        sessions.MapDelete("/{id}", endpoints.SignOutAsync);
    }

    private IResult List(HttpContext context)
    {
        UserSession caller = ApiCaller.Require(context);
        AuthManager authManager = _host.AuthManager;
        bool everyone = authManager.IsPermitted(PermissionSection.Administration, caller, PermissionFlag.View);

        List<SessionResponse> items = [.. WebSessionsOf(authManager)
            .Where(session => everyone || caller.User.Equals(session.User))
            .OrderByDescending(static session => session.LastSeen)
            .Select(session => Describe(session, caller))];

        return ApiJson.Ok(new ItemsResponse<SessionResponse>(items));
    }

    /// <summary>Signs a session out and closes its live streams. Signing out your own clears the cookie.</summary>
    private async Task<IResult> SignOutAsync(HttpContext context, string id)
    {
        UserSession caller = ApiCaller.Require(context);
        AuthManager authManager = _host.AuthManager;
        bool everyone = authManager.IsPermitted(PermissionSection.Administration, caller, PermissionFlag.Delete);

        UserSession? session = WebSessionsOf(authManager).FirstOrDefault(session =>
            (everyone || caller.User.Equals(session.User))
            && string.Equals(ApiKeys.IdOf(session), id, StringComparison.Ordinal)
        );

        if (session is null)
            return ApiProblem.NotFound();

        authManager.DeleteSession(session.Token);
        await authManager.SaveAsync();

        if (ReferenceEquals(session, caller))
            WebSessions.ClearCookie(context);

        _host.Log.Write(
            _host.GetClientEndPoint(context),
            "[" + caller.User.Username + "] Web UI session of " + session.User.Username + " was signed out."
        );

        return TypedResults.NoContent();
    }

    private static IEnumerable<UserSession> WebSessionsOf(AuthManager authManager) =>
        authManager.Sessions.Where(session =>
            (session.Type == UserSessionType.Web) && (session.User is not null)
            && !session.HasExpired(authManager.IdleTimeoutSeconds)
        );

    private static SessionResponse Describe(UserSession session, UserSession caller) =>
        new(
            ApiKeys.IdOf(session),
            session.User.Username,
            session.SignInMethod == WebSignInMethod.Keycloak ? ApiSignInMethod.Keycloak : ApiSignInMethod.Local,
            session.CreatedAt,
            session.LastSeen,
            session.LastSeenRemoteAddress?.ToString(),
            session.LastSeenUserAgent,
            ReferenceEquals(session, caller)
        );
}
