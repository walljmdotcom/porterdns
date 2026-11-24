using System;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using DnsServerCore.Tests.Auth;
using Xunit;

namespace DnsServerCore.Tests.Api;

/// <summary>
/// The login page's /auth/methods, and setting up two-factor sign-in through /me/totp. Codes are computed apart from
/// the server's own code.
/// </summary>
public sealed class MeTotpTests : IClassFixture<RunningWebService>
{
    private readonly WebServiceHarness _web;

    public MeTotpTests(RunningWebService running)
    {
        _web = running.Harness;
    }

    [Fact]
    public async Task AuthMethods_NeedNoSession_AndOfferLocalSignIn()
    {
        V1Reply reply = await _web.V1Async(HttpMethod.Get, "auth/methods");

        JsonElement methods = reply.Expect(HttpStatusCode.OK).Json;
        Assert.False(methods.GetProperty("oidc").GetProperty("enabled").GetBoolean());
        Assert.Equal("Keycloak", methods.GetProperty("oidc").GetProperty("label").GetString());
        Assert.True(methods.GetProperty("local").GetBoolean());
    }

    [Fact]
    public async Task SettingUp_NeedsACodeFromTheNewSecret_ThenSignInAsksForOne()
    {
        await Totp.AwayFromAStepBoundaryAsync();
        string user = await _web.CreateUserAsync("totp-setup");
        string session = await _web.ConsoleSignInAsync(user);

        (await ConfirmAsync(session, "123456")).Expect(HttpStatusCode.Conflict, "conflict");

        JsonElement started = (await _web.V1Async(HttpMethod.Post, "me/totp", session: session))
            .Expect(HttpStatusCode.OK).Json;
        string secret = started.GetProperty("secret").GetString() ?? "";
        string uri = started.GetProperty("uri").GetString() ?? "";
        Assert.StartsWith("otpauth://totp/", uri, StringComparison.Ordinal);
        Assert.Contains("secret=" + secret, uri, StringComparison.Ordinal);

        V1Reply wrong = await ConfirmAsync(session, Totp.Invalid(secret));
        wrong.Expect(HttpStatusCode.UnprocessableEntity, "validation-failed");
        Assert.True(wrong.Json.GetProperty("errors").TryGetProperty("code", out _));
        Assert.False(await TotpEnabledAsync(session));

        (await ConfirmAsync(session, Totp.Step(secret, 0))).Expect(HttpStatusCode.NoContent);

        Assert.True(await TotpEnabledAsync(session));
        (await SignInAsync(user, null)).Expect(HttpStatusCode.Unauthorized, "totp-required");
        (await SignInAsync(user, Totp.Step(secret, 0))).Expect(HttpStatusCode.Unauthorized, "invalid-credentials");
        (await SignInAsync(user, Totp.Step(secret, 1))).Expect(HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task AReset_KeepsTheOldSecretUntilTheNewOneIsConfirmed()
    {
        await Totp.AwayFromAStepBoundaryAsync();
        string user = await _web.CreateUserAsync("totp-reset");
        string oldSecret = _web.EnableTwoFactor(user);
        string session = await _web.ConsoleSignInAsync(user, totp: Totp.Step(oldSecret, -1));

        string newSecret = (await _web.V1Async(HttpMethod.Post, "me/totp", session: session))
            .Expect(HttpStatusCode.OK).Json.GetProperty("secret").GetString() ?? "";

        Assert.NotEqual(oldSecret, newSecret);
        Assert.Equal(oldSecret, _web.AuthManager.GetUser(user)?.TOTPKeyUri.Secret);
        await _web.ConsoleSignInAsync(user, totp: Totp.Step(oldSecret, 0));

        (await ConfirmAsync(session, Totp.Step(newSecret, 1))).Expect(HttpStatusCode.NoContent);

        Assert.Equal(newSecret, _web.AuthManager.GetUser(user)?.TOTPKeyUri.Secret);
    }

    [Fact]
    public async Task TurningItOff_DropsTheSecret()
    {
        string user = await _web.CreateUserAsync("totp-off");
        string secret = _web.EnableTwoFactor(user);
        await Totp.AwayFromAStepBoundaryAsync();
        string session = await _web.ConsoleSignInAsync(user, totp: Totp.Step(secret, 0));

        (await _web.V1Async(HttpMethod.Delete, "me/totp", session: session)).Expect(HttpStatusCode.NoContent);

        Assert.False(await TotpEnabledAsync(session));
        await _web.ConsoleSignInAsync(user);
    }

    private Task<V1Reply> ConfirmAsync(string session, string code) =>
        _web.V1Async(HttpMethod.Post, "me/totp/confirm", new { code }, session);

    private async Task<bool> TotpEnabledAsync(string session) =>
        (await _web.V1Async(HttpMethod.Get, "me", session: session)).Json.GetProperty("totpEnabled").GetBoolean();

    /// <summary>Signs in from its own address, so a refused code doesn't count toward loopback's lockout.</summary>
    private Task<V1Reply> SignInAsync(string username, string? totp) =>
        _web.V1Async(
            HttpMethod.Post,
            "auth/local",
            new { username, password = WebServiceHarness.UserPassword, totp },
            client: IPAddress.Parse("198.51.100.7")
        );
}
