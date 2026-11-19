using System;
using System.Globalization;
using System.Net;
using System.Threading.Tasks;
using Xunit;

namespace DnsServerCore.Tests.Auth;

/// <summary>
/// Two-factor sign-in with a time-based one-time password (TOTP) over the web service's HTTP API.
/// Each code is computed in the test from the secret the server hands out.
/// </summary>
public sealed class TwoFactorLoginTests : IClassFixture<RunningWebService>
{
    private const string InvalidCodeMessage = "Invalid time-based one-time password (TOTP) was attempted for user: ";

    private readonly WebServiceHarness _web;

    public TwoFactorLoginTests(RunningWebService running)
    {
        _web = running.Harness;
    }

    [Fact]
    public async Task OnceEnabled_IsRequiredAtLogin()
    {
        string user = await _web.CreateUserAsync("totp-required");
        string secret = await _web.EnableTwoFactorAsync(user);

        ApiReply withoutCode = await _web.LoginAsync(user, WebServiceHarness.UserPassword);
        ApiReply withCode = await _web.LoginAsync(
            user,
            WebServiceHarness.UserPassword,
            Totp.At(secret, DateTime.UtcNow)
        );

        Assert.Equal("2fa-required", withoutCode.Status);
        Assert.Equal(
            "A time-based one-time password (TOTP) is required for user: totp-required",
            withoutCode.ErrorMessage
        );
        withCode.EnsureOk();
        Assert.True(withCode.Root.GetProperty("totpEnabled").GetBoolean());
    }

    [Fact]
    public async Task InitAfterEnabling_GivesNoNewSecret()
    {
        string user = await _web.CreateUserAsync("totp-init-again");
        string secret = await _web.EnableTwoFactorAsync(user);
        string token = (await _web.LoginAsync(user, WebServiceHarness.UserPassword, Totp.At(secret, DateTime.UtcNow)))
            .EnsureOk()
            .Token;

        ApiReply init = (await _web.CallAsync("/api/user/2fa/init", token)).EnsureOk();

        Assert.True(init.Response.GetProperty("totpEnabled").GetBoolean());
        Assert.False(init.Response.TryGetProperty("secret", out _));
    }

    [Fact]
    public async Task WrongCode_IsRefused()
    {
        string user = await _web.CreateUserAsync("totp-wrong");
        string secret = await _web.EnableTwoFactorAsync(user);

        ApiReply login = await _web.LoginAsync(user, WebServiceHarness.UserPassword, Totp.Invalid(secret), Client(1));

        login.AssertError(InvalidCodeMessage + "totp-wrong");
    }

    [Fact]
    public async Task RightCodeWithAWrongPassword_IsRefused()
    {
        string user = await _web.CreateUserAsync("totp-wrong-password");
        string secret = await _web.EnableTwoFactorAsync(user);

        ApiReply login = await _web.LoginAsync(user, "not-the-password", Totp.At(secret, DateTime.UtcNow), Client(2));

        login.AssertError("Invalid username or password for user: totp-wrong-password");
    }

    [Fact]
    public async Task EnableWithAWrongCode_LeavesItOff()
    {
        string user = await _web.CreateUserAsync("totp-enable-wrong");
        string token = await _web.SignInAsync(user);
        string secret = WebServiceHarness.Secret((await _web.CallAsync("/api/user/2fa/init", token)).EnsureOk());

        ApiReply enable = await _web.CallAsync("/api/user/2fa/enable", token, ("totp", Totp.Invalid(secret)));

        enable.AssertError(InvalidCodeMessage + "totp-enable-wrong");
        (await _web.LoginAsync(user, WebServiceHarness.UserPassword)).EnsureOk();
    }

    /// <summary>
    /// The old API signs in through the same check as the console, so a code works once there too, and a code
    /// from minutes ago, which the server used to accept, is refused.
    /// </summary>
    [Fact]
    public async Task ACode_WorksOnceAndOnlyNearNow()
    {
        string user = await _web.CreateUserAsync("totp-replay");
        string secret = await _web.EnableTwoFactorAsync(user);
        await Totp.AwayFromAStepBoundaryAsync();
        string code = Totp.Step(secret, 0);

        ApiReply first = await _web.LoginAsync(user, WebServiceHarness.UserPassword, code);
        ApiReply again = await _web.LoginAsync(user, WebServiceHarness.UserPassword, code, Client(3));

        string stale = await _web.CreateUserAsync("totp-stale");
        string staleSecret = await _web.EnableTwoFactorAsync(stale);
        ApiReply minutesAgo = await _web.LoginAsync(
            stale,
            WebServiceHarness.UserPassword,
            Totp.At(staleSecret, DateTime.UtcNow.AddSeconds(-270)),
            Client(4)
        );

        first.EnsureOk();
        again.AssertError(InvalidCodeMessage + user);
        minutesAgo.AssertError(InvalidCodeMessage + stale);
    }

    [Fact]
    public async Task AnAdminCanTurnItOffButNotOn()
    {
        string user = await _web.CreateUserAsync("totp-admin");
        await _web.EnableTwoFactorAsync(user);

        (await _web.SetUserAsync(user, ("totpEnabled", "false"))).EnsureOk();
        ApiReply login = await _web.LoginAsync(user, WebServiceHarness.UserPassword);
        ApiReply turnOn = await _web.SetUserAsync(user, ("totpEnabled", "true"));

        login.EnsureOk();
        Assert.False(login.Root.GetProperty("totpEnabled").GetBoolean());
        turnOn.AssertError("Time-based one-time password (TOTP) can be enabled only by the user themselves.");
    }

    private static IPAddress Client(int host) =>
        IPAddress.Parse("198.51.100." + host.ToString(CultureInfo.InvariantCulture));

}
