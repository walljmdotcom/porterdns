using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Security.Claims;
using System.Text.Json;
using System.Threading.Tasks;
using DnsServerCore.Tests.Auth;
using Xunit;

namespace DnsServerCore.Tests.Api;

/// <summary>
/// Changing your own password through PUT /api/v1/me/password. Each test that fails a password on purpose sends
/// its own client address.
/// </summary>
public sealed class MePasswordTests : IClassFixture<RunningWebService>
{
    private const string NewPassword = "me-new-password";

    private readonly WebServiceHarness _web;

    public MePasswordTests(RunningWebService running)
    {
        _web = running.Harness;
    }

    [Fact]
    public async Task Change_EndsTheUsersOtherSessions_AndKeepsThisOneAndTheirTokens()
    {
        string user = await _web.CreateUserAsync("me-pw-change");
        string session = await _web.ConsoleSignInAsync(user);
        string otherConsole = await _web.ConsoleSignInAsync(user);
        string oldApi = await _web.SignInAsync(user);
        string token = (await _web.CallAsync(
            "/api/user/createToken",
            null,
            ("user", user),
            ("pass", WebServiceHarness.UserPassword),
            ("tokenName", "me-pw-script")
        )).EnsureOk().Token;
        string bystander = await _web.ConsoleSignInAsync(await _web.CreateUserAsync("me-pw-bystander"));

        V1Reply change = await ChangeAsync(session, WebServiceHarness.UserPassword, NewPassword);

        change.Expect(HttpStatusCode.NoContent);
        (await _web.V1Async(HttpMethod.Get, "me", session: session)).Expect(HttpStatusCode.OK);
        (await _web.V1Async(HttpMethod.Get, "me", session: otherConsole)).Expect(HttpStatusCode.Unauthorized);
        Assert.Equal("invalid-token", (await _web.CallAsync("/api/user/session/get", oldApi)).Status);
        (await _web.CallAsync("/api/user/session/get", token)).EnsureOk();
        (await _web.V1Async(HttpMethod.Get, "me", session: bystander)).Expect(HttpStatusCode.OK);
        await _web.ConsoleSignInAsync(user, NewPassword);
        (await SignInAsync(user, WebServiceHarness.UserPassword, Client(1)))
            .Expect(HttpStatusCode.Unauthorized, "invalid-credentials");
    }

    [Fact]
    public async Task AWrongCurrentPassword_IsRefused_AndCountsTowardLockout()
    {
        string user = await _web.CreateUserAsync("me-pw-wrong");
        string session = await _web.ConsoleSignInAsync(user);
        string other = await _web.ConsoleSignInAsync(user);

        V1Reply change = await ChangeAsync(session, "not-the-password", NewPassword, Client(2));

        change.Expect(HttpStatusCode.Unauthorized, "invalid-credentials");
        Assert.Equal(4, change.Json.GetProperty("attemptsLeft").GetInt32());
        (await _web.V1Async(HttpMethod.Get, "me", session: other)).Expect(HttpStatusCode.OK);
        await _web.ConsoleSignInAsync(user);
    }

    /// <summary>A signed-in user changing their password isn't asked for a TOTP code again.</summary>
    [Fact]
    public async Task WithTwoFactor_TheCurrentPasswordIsEnough()
    {
        string user = await _web.CreateUserAsync("me-pw-totp");
        string secret = await _web.EnableTwoFactorAsync(user);
        string session = await _web.ConsoleSignInAsync(user, totp: Totp.Step(secret, 0));

        (await ChangeAsync(session, WebServiceHarness.UserPassword, NewPassword)).Expect(HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task MissingFields_AreListed()
    {
        string session = await _web.ConsoleSignInAsync(await _web.CreateUserAsync("me-pw-missing"));

        V1Reply reply = await _web.V1Async(HttpMethod.Put, "me/password", new { currentPassword = "" }, session);

        reply.Expect(HttpStatusCode.UnprocessableEntity, "validation-failed");
        JsonElement errors = reply.Json.GetProperty("errors");
        Assert.True(errors.TryGetProperty("currentPassword", out _));
        Assert.True(errors.TryGetProperty("newPassword", out _));
    }

    [Fact]
    public async Task AKeycloakUser_HasNoPasswordToChange()
    {
        (await _web.CallAsync(
            "/api/admin/sso/set",
            await _web.AdminTokenAsync(),
            ("ssoAllowSignup", "true"),
            ("ssoAllowSignupOnlyForMappedUsers", "false")
        )).EnsureOk();
        SsoOutcome sso = await _web.FinishConsoleSsoLoginAsync(
            "/console/",
            new Claim("sub", "sub-me-pw-sso"),
            new Claim("email", "me-pw-sso@example.test")
        );

        V1Reply reply = await ChangeAsync(sso.Token, "anything", NewPassword);

        reply.Expect(HttpStatusCode.UnprocessableEntity, "validation-failed");
        Assert.Equal(JsonValueKind.Null, reply.Json.GetProperty("errors").ValueKind);
    }

    private static IPAddress Client(int host) =>
        IPAddress.Parse("192.0.2." + host.ToString(CultureInfo.InvariantCulture));

    private Task<V1Reply> ChangeAsync(string? session, string current, string next, IPAddress? client = null) =>
        _web.V1Async(
            HttpMethod.Put,
            "me/password",
            new { currentPassword = current, newPassword = next },
            session,
            client
        );

    private Task<V1Reply> SignInAsync(string username, string password, IPAddress client) =>
        _web.V1Async(HttpMethod.Post, "auth/local", new { username, password }, client: client);
}
