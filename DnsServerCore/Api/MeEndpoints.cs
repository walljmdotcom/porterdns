#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using DnsServerCore.Auth;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace DnsServerCore.Api;

internal enum ApiUserType : byte
{
    Local,
    Keycloak,
}

internal readonly record struct SectionFlags(bool View, bool Modify, bool Delete);

internal sealed record MeResponse(
    string Username,
    string DisplayName,
    ApiUserType Type,
    IReadOnlyList<string> Groups,
    IReadOnlyDictionary<string, SectionFlags> Permissions,
    bool TotpEnabled,
    int IdleTimeoutSeconds
);

internal sealed record PasswordChangeRequest(string? CurrentPassword, string? NewPassword);

/// <summary>The signed-in user's own account under /api/v1/me. Each needs only a session.</summary>
internal sealed class MeEndpoints
{
    private readonly IApiHost _host;

    private MeEndpoints(IApiHost host)
    {
        _host = host;
    }

    public static void Map(RouteGroupBuilder api, IApiHost host)
    {
        MeEndpoints endpoints = new(host);
        RouteGroupBuilder me = api.MapGroup("/me");

        me.MapGet("", endpoints.Get);
        me.MapPut("/password", endpoints.ChangePasswordAsync);
    }

    private IResult Get(HttpContext context)
    {
        User user = RequireSession(context).User;
        AuthManager authManager = _host.AuthManager;

        Dictionary<string, SectionFlags> permissions = new(ApiSections.All.Length, StringComparer.Ordinal);
        foreach (PermissionSection section in ApiSections.All)
        {
            permissions[ApiSections.NameOf(section)] = new SectionFlags(
                authManager.IsPermitted(section, user, PermissionFlag.View),
                authManager.IsPermitted(section, user, PermissionFlag.Modify),
                authManager.IsPermitted(section, user, PermissionFlag.Delete)
            );
        }

        List<string> groups = [.. user.MemberOfGroups.Select(static group => group.Name)];
        groups.Sort(StringComparer.OrdinalIgnoreCase);

        return ApiJson.Ok(
            new MeResponse(
                user.Username,
                user.DisplayName,
                user.Type == UserType.RemoteSSO ? ApiUserType.Keycloak : ApiUserType.Local,
                groups,
                permissions,
                user.TOTPEnabled,
                authManager.IdleTimeoutSeconds
            )
        );
    }

    /// <summary>
    /// Changes a local user's password after checking the current one, and signs out their other sessions. A wrong
    /// current password counts toward the address's lockout like a failed sign-in.
    /// </summary>
    private async Task<IResult> ChangePasswordAsync(HttpContext context, CancellationToken cancellationToken)
    {
        UserSession session = RequireSession(context);
        PasswordChangeRequest body = await ApiJson.ReadBodyAsync<PasswordChangeRequest>(
            context.Request,
            cancellationToken
        );

        if (session.User.Type != UserType.Local)
            return ApiProblem.ValidationFailed(null, "Keycloak manages this account's password.");

        Dictionary<string, string[]> errors = [];
        if (string.IsNullOrEmpty(body.CurrentPassword))
            errors["currentPassword"] = ["Enter your current password."];

        if (string.IsNullOrEmpty(body.NewPassword))
            errors["newPassword"] = ["Enter a new password."];

        if ((body.CurrentPassword is not string currentPassword) || (body.NewPassword is not string newPassword)
            || (errors.Count > 0))
        {
            return ApiProblem.ValidationFailed(errors);
        }

        AuthManager authManager = _host.AuthManager;
        IPEndPoint client = _host.GetClientEndPoint(context);

        SignInResult result = await authManager.ChangeOwnPasswordAsync(
            session,
            currentPassword,
            newPassword,
            client.Address,
            cancellationToken
        );

        switch (result.Outcome)
        {
            case SignInOutcome.SignedIn:
                authManager.SaveConfigFile();
                _host.Log.Write(client, "[" + session.User.Username + "] Password was changed successfully.");
                return TypedResults.NoContent();

            case SignInOutcome.LockedOut:
                return ApiProblem.LockedOut(result.RetryAfterSeconds);

            default:
                return ApiProblem.InvalidCredentials("The current password is wrong.", result.AttemptsLeft);
        }
    }

    /// <summary>The session <see cref="ConsoleSessionFilter"/> required before the endpoint ran.</summary>
    private static UserSession RequireSession(HttpContext context) =>
        ConsoleSessions.Current(context)
        ?? throw new InvalidOperationException("An endpoint that needs a session ran without one.");
}
