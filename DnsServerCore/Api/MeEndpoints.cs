#nullable enable

using System;
using System.Collections.Generic;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using DnsServerCore.Auth;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using TechnitiumLibrary.Security.OTP;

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

/// <param name="Uri">The otpauth:// URI an authenticator app reads, usually from a QR code.</param>
internal sealed record TotpSetupResponse(string Secret, string Uri);

internal sealed record TotpConfirmRequest(string? Code);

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
        RouteGroupBuilder me = api.MapGroup("/me").AllowAnySignedInCaller();

        me.MapGet("", endpoints.Get);
        me.MapPut("/password", endpoints.ChangePasswordAsync).RequireWebSession();
        me.MapPost("/totp", endpoints.StartTotpSetup).RequireWebSession();
        me.MapPost("/totp/confirm", endpoints.ConfirmTotpSetupAsync).RequireWebSession();
        // Typed as a Func so it isn't bound as a RequestDelegate, which would drop the result it returns.
        me.MapDelete("/totp", (Func<HttpContext, Task<IResult>>)endpoints.DisableTotpAsync).RequireWebSession();
    }

    /// <summary>The caller's account. Called with a token, the permissions are the ones the token holds now.</summary>
    private IResult Get(HttpContext context)
    {
        UserSession caller = ApiCaller.Require(context);
        User user = caller.User;
        AuthManager authManager = _host.AuthManager;

        return ApiJson.Ok(
            new MeResponse(
                user.Username,
                user.DisplayName,
                ApiUsers.TypeOf(user),
                ApiUsers.GroupNamesOf(user),
                ApiSections.Map((section, flag) => authManager.IsPermitted(section, caller, flag)),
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
        UserSession session = ApiCaller.Require(context);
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
                await authManager.SaveAsync();
                _host.Log.Write(client, "[" + session.User.Username + "] Password was changed successfully.");
                return TypedResults.NoContent();

            case SignInOutcome.LockedOut:
                return ApiProblem.LockedOut(result.RetryAfterSeconds);

            default:
                return ApiProblem.InvalidCredentials("The current password is wrong.", result.AttemptsLeft);
        }
    }

    /// <summary>
    /// Starts setting up two-factor sign-in with a new secret. A secret already in use keeps working until the new
    /// one is confirmed.
    /// </summary>
    private IResult StartTotpSetup(HttpContext context)
    {
        User user = ApiCaller.Require(context).User;
        if (user.Type != UserType.Local)
            return ApiProblem.ValidationFailed(null, "Keycloak manages this account's two-factor sign-in.");

        AuthenticatorKeyUri keyUri = _host.AuthManager.BeginTotpSetup(user, _host.ServerDomain);
        return ApiJson.Ok(new TotpSetupResponse(keyUri.Secret, keyUri.ToString()));
    }

    private async Task<IResult> ConfirmTotpSetupAsync(HttpContext context, CancellationToken cancellationToken)
    {
        User user = ApiCaller.Require(context).User;
        TotpConfirmRequest body = await ApiJson.ReadBodyAsync<TotpConfirmRequest>(context.Request, cancellationToken);

        if (string.IsNullOrEmpty(body.Code))
            return ApiProblem.ValidationFailed(new Dictionary<string, string[]> { ["code"] = ["Enter the code."] });

        AuthManager authManager = _host.AuthManager;

        switch (authManager.ConfirmTotpSetup(user, body.Code))
        {
            case TotpSetupResult.Enabled:
                await authManager.SaveAsync();
                _host.Log.Write(
                    _host.GetClientEndPoint(context),
                    "[" + user.Username + "] Two-factor sign-in was set up with a new secret."
                );
                return TypedResults.NoContent();

            case TotpSetupResult.NotStarted:
                return ApiProblem.Conflict("Start two-factor setup first.");

            default:
                return ApiProblem.ValidationFailed(
                    new Dictionary<string, string[]> { ["code"] = ["The code is wrong or was already used."] }
                );
        }
    }

    private async Task<IResult> DisableTotpAsync(HttpContext context)
    {
        User user = ApiCaller.Require(context).User;
        if (user.Type != UserType.Local)
            return ApiProblem.ValidationFailed(null, "Keycloak manages this account's two-factor sign-in.");

        AuthManager authManager = _host.AuthManager;
        authManager.DisableTotp(user);
        await authManager.SaveAsync();
        _host.Log.Write(_host.GetClientEndPoint(context), "[" + user.Username + "] Two-factor sign-in was turned off.");

        return TypedResults.NoContent();
    }
}
