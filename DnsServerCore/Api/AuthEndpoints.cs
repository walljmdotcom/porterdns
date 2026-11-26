#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using DnsServerCore.Auth;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Primitives;

namespace DnsServerCore.Api;

internal sealed record LocalSignInRequest(string? Username, string? Password, string? Totp);

internal sealed record OidcMethod(bool Enabled, string Label);

internal sealed record AuthMethodsResponse(OidcMethod Oidc, bool Local);

/// <summary>Web UI sign-in and sign-out under /api/v1/auth.</summary>
internal sealed class AuthEndpoints
{
    /// <summary>What the login page's single sign-on button says. The server keeps no name for its provider.</summary>
    private const string OidcLabel = "Keycloak";

    private readonly IApiHost _host;

    private AuthEndpoints(IApiHost host)
    {
        _host = host;
    }

    public static void Map(RouteGroupBuilder api, IApiHost host)
    {
        AuthEndpoints endpoints = new(host);
        RouteGroupBuilder auth = api.MapGroup("/auth");

        auth.MapGet("/methods", endpoints.Methods).AllowAnonymous();
        auth.MapPost("/local", endpoints.SignInLocalAsync).AllowAnonymous();
        // Typed as a Func so neither is bound as a RequestDelegate, which would drop the result it returns.
        auth.MapPost("/sign-out", (Func<HttpContext, Task<IResult>>)endpoints.SignOutAsync)
            .RequireWebSession()
            .AllowAnySignedInCaller();
        auth.MapGet("/oidc/start", (Func<HttpContext, Task<IResult>>)endpoints.StartOidcAsync).AllowAnonymous();
    }

    /// <summary>
    /// The sign-in methods the login page offers. Local sign-in is offered while any local user is enabled.
    /// </summary>
    private IResult Methods()
    {
        bool local = _host.AuthManager.Users.Any(static user => (user.Type == UserType.Local) && !user.Disabled);
        return ApiJson.Ok(new AuthMethodsResponse(new OidcMethod(_host.SsoEnabled, OidcLabel), local));
    }

    /// <summary>
    /// Signs a local user in with a password, then a TOTP code when they have one. A missing code answers
    /// totp-required, so the login page asks for it and sends both again.
    /// </summary>
    private async Task<IResult> SignInLocalAsync(HttpContext context, CancellationToken cancellationToken)
    {
        LocalSignInRequest body = await ApiJson.ReadBodyAsync<LocalSignInRequest>(context.Request, cancellationToken);

        Dictionary<string, string[]> errors = [];
        string? username = body.Username;
        string? password = body.Password;

        if (string.IsNullOrEmpty(username))
            errors["username"] = ["Enter a username."];
        else if (!User.IsUsernameValid(username))
            errors["username"] = ["Not a valid username."];

        if (string.IsNullOrEmpty(password))
            errors["password"] = ["Enter a password."];

        if ((username is null) || (password is null) || (errors.Count > 0))
            return ApiProblem.ValidationFailed(errors);

        AuthManager authManager = _host.AuthManager;
        IPEndPoint client = _host.GetClientEndPoint(context);

        SignInResult result = await authManager.SignInLocalAsync(
            username,
            password,
            string.IsNullOrEmpty(body.Totp) ? null : body.Totp,
            client.Address,
            true,
            cancellationToken
        );

        switch (result.Outcome)
        {
            case SignInOutcome.SignedIn when result.User is User user:
                if (ApiCaller.Current(context) is { Type: UserSessionType.Web } previous)
                    authManager.DeleteSession(previous.Token);

                WebSessions.Start(context, authManager, user, WebSignInMethod.Local, client.Address);
                await authManager.SaveAsync();
                _host.Log.Write(client, "[" + user.Username + "] User signed in to the web UI.");
                return TypedResults.NoContent();

            case SignInOutcome.TotpRequired:
                return ApiProblem.TotpRequired();

            case SignInOutcome.LockedOut:
                _host.Log.Write(client, "[" + username + "] Web UI sign-in refused: too many failed attempts.");
                return ApiProblem.LockedOut(result.RetryAfterSeconds);

            case SignInOutcome.Disabled:
                _host.Log.Write(client, "[" + username + "] Web UI sign-in refused: the account is disabled.");
                return ApiProblem.AccountDisabled();

            case SignInOutcome.InvalidTotp:
                _host.Log.Write(client, "[" + username + "] Web UI sign-in failed: wrong or used TOTP code.");
                return ApiProblem.InvalidCredentials("The code is wrong or was already used.", result.AttemptsLeft);

            default:
                _host.Log.Write(client, "[" + username + "] Web UI sign-in failed: wrong username or password.");
                return ApiProblem.InvalidCredentials("The username or password is wrong.", result.AttemptsLeft);
        }
    }

    private async Task<IResult> SignOutAsync(HttpContext context)
    {
        AuthManager authManager = _host.AuthManager;

        if (ApiCaller.Current(context) is UserSession session)
        {
            authManager.DeleteSession(session.Token);
            await authManager.SaveAsync();
            _host.Log.Write(_host.GetClientEndPoint(context), "[" + session.User.Username + "] User signed out.");
        }

        WebSessions.ClearCookie(context);
        return TypedResults.NoContent();
    }

    /// <summary>
    /// Sends the browser to Keycloak. The callback at /sso/callback signs the user in and returns them to
    /// <c>return</c>, a web UI path.
    /// </summary>
    private async Task<IResult> StartOidcAsync(HttpContext context)
    {
        StringValues returnValues = context.Request.Query["return"];
        if (returnValues.Count > 1)
            return ApiProblem.BadRequest("Send one return path.");

        string returnPath = returnValues.Count == 0 ? WebSso.WebRoot : returnValues[0] ?? "";
        if (!WebSso.IsWebPath(returnPath))
            return ApiProblem.BadRequest("The return path must be a web UI path on this server.");

        if (!_host.SsoEnabled)
            return ApiProblem.Unavailable("Single sign-on is turned off.");

        AuthenticationProperties properties = new() { RedirectUri = returnPath };
        WebSso.SetReturnPath(properties, returnPath);

        try
        {
            await context.ChallengeAsync(OpenIdConnectDefaults.AuthenticationScheme, properties);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _host.Log.Write(_host.GetClientEndPoint(context), ex);
            return ApiProblem.Unavailable("Keycloak can't be reached.");
        }

        return Results.Empty;
    }
}
