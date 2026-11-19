using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using Xunit;

namespace DnsServerCore.Tests.Auth;

/// <summary>
/// A signed-in user changing their own password through the old HTTP API. Each test that fails a password on
/// purpose sends its own client address, so the failures don't count against other tests.
/// </summary>
public sealed class PasswordChangeTests : IClassFixture<RunningWebService>
{
    private const string NewPassword = "changed-test-password";

    private readonly WebServiceHarness _web;

    public PasswordChangeTests(RunningWebService running)
    {
        _web = running.Harness;
    }

    /// <summary>
    /// Changing the password signs out the user's other sessions, console ones included, and keeps the one that
    /// made the change and the user's API tokens.
    /// </summary>
    [Fact]
    public async Task ChangePassword_TheNewPasswordWorksTheOldOneNoLonger_AndOtherSessionsEnd()
    {
        string user = await _web.CreateUserAsync("pw-change");
        string session = await _web.SignInAsync(user);
        string other = await _web.SignInAsync(user);
        string console = await _web.ConsoleSignInAsync(user);
        string token = (await _web.CallAsync(
            "/api/user/createToken",
            null,
            ("user", user),
            ("pass", WebServiceHarness.UserPassword),
            ("tokenName", "pw-change-script")
        )).EnsureOk().Token;

        (await ChangeAsync(session, WebServiceHarness.UserPassword, NewPassword)).EnsureOk();

        (await _web.LoginAsync(user, NewPassword)).EnsureOk();
        (await _web.LoginAsync(user, WebServiceHarness.UserPassword, client: Client(1)))
            .AssertError("Invalid username or password for user: " + user);
        (await _web.CallAsync("/api/user/session/get", session)).EnsureOk();
        Assert.Equal("invalid-token", (await _web.CallAsync("/api/user/session/get", other)).Status);
        (await _web.V1Async(HttpMethod.Get, "me", session: console)).Expect(HttpStatusCode.Unauthorized);
        (await _web.CallAsync("/api/user/session/get", token)).EnsureOk();
    }

    /// <summary>
    /// An admin resetting a password through the old API ends the user's sessions, as for a compromised account, and
    /// keeps their API tokens and the admin's own session.
    /// </summary>
    [Fact]
    public async Task AnAdminReset_EndsTheUsersSessions_AndKeepsTheirTokens()
    {
        string user = await _web.CreateUserAsync("pw-reset-old");
        string session = await _web.SignInAsync(user);
        string console = await _web.ConsoleSignInAsync(user);
        string token = (await _web.CallAsync(
            "/api/user/createToken",
            null,
            ("user", user),
            ("pass", WebServiceHarness.UserPassword),
            ("tokenName", "pw-reset-script")
        )).EnsureOk().Token;
        object dashboardView = new { dashboard = WebServiceHarness.Flags(true) };
        (_, string v1Token) = await _web.CreateApiTokenAsync(console, dashboardView);

        (await _web.SetUserAsync(user, ("newPass", NewPassword))).EnsureOk();

        Assert.Equal("invalid-token", (await _web.CallAsync("/api/user/session/get", session)).Status);
        (await _web.V1Async(HttpMethod.Get, "me", session: console)).Expect(HttpStatusCode.Unauthorized);
        (await _web.CallAsync("/api/user/session/get", token)).EnsureOk();
        (await _web.V1WithTokenAsync(HttpMethod.Get, "me", v1Token)).Expect(HttpStatusCode.OK);
        (await _web.CallAsync("/api/user/session/get", await _web.AdminTokenAsync())).EnsureOk();
        (await _web.LoginAsync(user, NewPassword)).EnsureOk();
    }

    [Fact]
    public async Task ChangePassword_WithTheWrongCurrentPassword_IsRefusedAndChangesNothing()
    {
        string user = await _web.CreateUserAsync("pw-wrong");
        string session = await _web.SignInAsync(user);

        ApiReply reply = await ChangeAsync(session, "not-the-password", NewPassword, Client(2));

        reply.AssertError("Invalid username or password for user: " + user);
        (await _web.LoginAsync(user, WebServiceHarness.UserPassword)).EnsureOk();
        (await _web.LoginAsync(user, NewPassword, client: Client(3)))
            .AssertError("Invalid username or password for user: " + user);
    }

    [Fact]
    public async Task ChangePassword_WithAnApiToken_IsRefused()
    {
        string user = await _web.CreateUserAsync("pw-token");
        string token = (await _web.CallAsync(
            "/api/user/createToken",
            null,
            ("user", user),
            ("pass", WebServiceHarness.UserPassword),
            ("tokenName", "pw-script")
        )).EnsureOk().Token;

        ApiReply reply = await ChangeAsync(token, WebServiceHarness.UserPassword, NewPassword);

        reply.AssertError("Access was denied.");
        (await _web.LoginAsync(user, WebServiceHarness.UserPassword)).EnsureOk();
    }

    [Fact]
    public async Task AdminSettingAUsersPassword_NeedsNoCurrentPassword()
    {
        string user = await _web.CreateUserAsync("pw-admin-set");

        (await _web.SetUserAsync(user, ("newPass", NewPassword))).EnsureOk();

        (await _web.LoginAsync(user, NewPassword)).EnsureOk();
    }

    private static IPAddress Client(int host) =>
        IPAddress.Parse("198.51.100." + host.ToString(CultureInfo.InvariantCulture));

    private Task<ApiReply> ChangeAsync(string token, string current, string next, IPAddress? client = null) =>
        _web.CallFromAsync(client, "/api/user/changePassword", token, ("pass", current), ("newPass", next));
}
