using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Xunit;

namespace DnsServerCore.Tests.Auth;

/// <summary>Sessions, API tokens, and single-use tokens over the web service's HTTP API.</summary>
public sealed class SessionAndTokenTests : IClassFixture<RunningWebService>
{
    private const string InvalidTokenMessage = "Invalid token or session expired.";

    private readonly WebServiceHarness _web;

    public SessionAndTokenTests(RunningWebService running)
    {
        _web = running.Harness;
    }

    [Theory]
    [InlineData(null)]
    [InlineData("0000000000000000000000000000000000000000000000000000000000000000")]
    public async Task MissingOrUnknownToken_IsAnInvalidToken(string? token)
    {
        ApiReply reply = await _web.CallAsync("/api/zones/list", token);

        Assert.Equal("invalid-token", reply.Status);
        Assert.Equal(InvalidTokenMessage, reply.ErrorMessage);
    }

    [Fact]
    public async Task ApiToken_FromAPassword_WorksAsABearerTokenAndAsAParameter()
    {
        string user = await _web.CreateUserAsync("token-password");

        ApiReply created = (await _web.CallAsync(
            "/api/user/createToken",
            null,
            ("user", user),
            ("pass", WebServiceHarness.UserPassword),
            ("tokenName", "grafana")
        )).EnsureOk();

        Assert.Equal(user, created.Root.GetProperty("username").GetString());
        Assert.Equal("grafana", created.Root.GetProperty("tokenName").GetString());
        (await _web.CallAsync("/api/zones/list", created.Token)).EnsureOk();
        (await _web.CallAsync("/api/zones/list", null, ("token", created.Token))).EnsureOk();

        JsonElement listed = await FindSessionAsync(created.Token);
        Assert.Equal("ApiToken", listed.GetProperty("type").GetString());
        Assert.Equal("grafana", listed.GetProperty("tokenName").GetString());
    }

    [Fact]
    public async Task ApiToken_FromASession_NeedsNoPassword()
    {
        string user = await _web.CreateUserAsync("token-session");
        string session = await _web.SignInAsync(user);

        ApiReply created = (await _web.CallAsync("/api/user/createToken", session, ("tokenName", "script"))).EnsureOk();

        Assert.Equal(user, created.Root.GetProperty("username").GetString());
        Assert.Equal("ApiToken", (await FindSessionAsync(created.Token)).GetProperty("type").GetString());
    }

    [Fact]
    public async Task ApiToken_ForAnotherUser_CanBeMadeByAnAdmin()
    {
        string user = await _web.CreateUserAsync("token-admin-made");

        ApiReply created = (await _web.CallAsync(
            "/api/admin/sessions/createToken",
            await _web.AdminTokenAsync(),
            ("user", user),
            ("tokenName", "made-by-admin")
        )).EnsureOk();

        Assert.Equal(user, created.Response.GetProperty("username").GetString());
        string token = created.Response.GetProperty("token").GetString() ?? "";
        (await _web.CallAsync("/api/zones/list", token)).EnsureOk();
    }

    [Theory]
    [InlineData("/api/user/2fa/init")]
    [InlineData("/api/user/createSingleUseToken")]
    [InlineData("/api/user/profile/set")]
    public async Task ApiToken_CannotDoWhatOnlyASignedInUserCan(string path)
    {
        string user = await _web.CreateUserAsync("token-limits-" + path.Split('/').Last().ToLowerInvariant());
        string session = await _web.SignInAsync(user);
        string token = await CreateTokenAsync(session, "limits");

        ApiReply reply = await _web.CallAsync(path, token);

        reply.AssertError("Access was denied.");
    }

    [Fact]
    public async Task SingleUseToken_WorksOnce()
    {
        string user = await _web.CreateUserAsync("token-single-use");
        string session = await _web.SignInAsync(user);
        ApiReply created = (await _web.CallAsync("/api/user/createSingleUseToken", session)).EnsureOk();
        string token = created.Response.GetProperty("token").GetString() ?? "";

        ApiReply first = await _web.CallAsync("/api/zones/list", token);
        ApiReply second = await _web.CallAsync("/api/zones/list", token);

        first.EnsureOk();
        Assert.Equal("invalid-token", second.Status);
    }

    [Fact]
    public async Task Logout_EndsTheSession()
    {
        string user = await _web.CreateUserAsync("session-logout");
        string session = await _web.SignInAsync(user);

        (await _web.CallAsync("/api/user/logout", session)).EnsureOk();
        ApiReply after = await _web.CallAsync("/api/user/session/get", session);

        Assert.Equal("invalid-token", after.Status);
        Assert.Equal(InvalidTokenMessage, after.ErrorMessage);
    }

    [Fact]
    public async Task DeleteSession_EndsAnotherSessionOfTheSameUser()
    {
        string user = await _web.CreateUserAsync("session-delete-own");
        string current = await _web.SignInAsync(user);
        string other = await _web.SignInAsync(user);

        (await _web.CallAsync("/api/user/session/delete", current, ("partialToken", other[..16]))).EnsureOk();

        Assert.Equal("invalid-token", (await _web.CallAsync("/api/user/session/get", other)).Status);
        (await _web.CallAsync("/api/user/session/get", current)).EnsureOk();
    }

    [Fact]
    public async Task DeleteSession_RefusesTheCurrentSession()
    {
        string user = await _web.CreateUserAsync("session-delete-current");
        string current = await _web.SignInAsync(user);

        ApiReply reply = await _web.CallAsync("/api/user/session/delete", current, ("partialToken", current[..16]));

        reply.AssertError("Invalid operation: cannot delete current session.");
    }

    [Fact]
    public async Task DeleteSession_RefusesAnotherUsersSession()
    {
        string user = await _web.CreateUserAsync("session-delete-mine");
        string victim = await _web.CreateUserAsync("session-delete-theirs");
        string current = await _web.SignInAsync(user);
        string theirs = await _web.SignInAsync(victim);

        ApiReply reply = await _web.CallAsync("/api/user/session/delete", current, ("partialToken", theirs[..16]));

        reply.AssertError("No such active session was found for partial token: " + theirs[..16]);
        (await _web.CallAsync("/api/user/session/get", theirs)).EnsureOk();
    }

    [Fact]
    public async Task AdminDeleteSession_EndsAnotherUsersSession()
    {
        string user = await _web.CreateUserAsync("session-admin-delete");
        string session = await _web.SignInAsync(user);

        string admin = await _web.AdminTokenAsync();
        (await _web.CallAsync("/api/admin/sessions/delete", admin, ("partialToken", session[..16]))).EnsureOk();

        Assert.Equal("invalid-token", (await _web.CallAsync("/api/user/session/get", session)).Status);
    }

    [Fact]
    public async Task AdminDeleteSession_IsDeniedToOtherUsers()
    {
        string user = await _web.CreateUserAsync("session-admin-denied");
        string session = await _web.SignInAsync(user);
        string other = await _web.SignInAsync(user);

        ApiReply reply = await _web.CallAsync("/api/admin/sessions/delete", session, ("partialToken", other[..16]));

        reply.AssertError("Access was denied.");
    }

    /// <summary>
    /// Disabling a user deletes their sign-in sessions but keeps their API tokens, which are refused
    /// while the user is disabled and work again once the user is enabled.
    /// </summary>
    [Fact]
    public async Task DisablingAUser_EndsSessionsAndSuspendsApiTokens()
    {
        string user = await _web.CreateUserAsync("session-disabled");
        string session = await _web.SignInAsync(user);
        string token = await CreateTokenAsync(session, "kept");

        (await _web.SetUserAsync(user, ("disabled", "true"))).EnsureOk();
        ApiReply sessionWhileDisabled = await _web.CallAsync("/api/zones/list", session);
        ApiReply tokenWhileDisabled = await _web.CallAsync("/api/zones/list", token);
        (await _web.SetUserAsync(user, ("disabled", "false"))).EnsureOk();
        ApiReply sessionAfter = await _web.CallAsync("/api/zones/list", session);
        ApiReply tokenAfter = await _web.CallAsync("/api/zones/list", token);

        Assert.Equal("invalid-token", sessionWhileDisabled.Status);
        Assert.Equal("invalid-token", tokenWhileDisabled.Status);
        Assert.Equal("invalid-token", sessionAfter.Status);
        tokenAfter.EnsureOk();
    }

    [Theory]
    [InlineData("1", 60)]
    [InlineData("59", 60)]
    [InlineData("0", 0)]
    [InlineData("3600", 3600)]
    public async Task SessionTimeout_AboveZeroButUnderAMinute_IsRaisedToAMinute(string requested, int stored)
    {
        string user = await _web.CreateUserAsync("session-timeout-" + requested);
        string session = await _web.SignInAsync(user);

        ApiReply reply = await _web.CallAsync("/api/user/profile/set", session, ("sessionTimeoutSeconds", requested));

        reply.EnsureOk();

        Assert.Equal(stored, reply.Response.GetProperty("sessionTimeoutSeconds").GetInt32());
    }

    [Fact]
    public async Task NewUser_HasAThirtyMinuteTimeout()
    {
        string user = await _web.CreateUserAsync("session-timeout-default");

        ApiReply reply = (await _web.GetUserAsync(user)).EnsureOk();

        Assert.Equal(1800,reply.Response.GetProperty("sessionTimeoutSeconds").GetInt32());
    }

    private async Task<string> CreateTokenAsync(string session, string tokenName) =>
        (await _web.CallAsync("/api/user/createToken", session, ("tokenName", tokenName))).EnsureOk().Token;

    private async Task<JsonElement> FindSessionAsync(string token)
    {
        ApiReply list = (await _web.CallAsync("/api/admin/sessions/list", await _web.AdminTokenAsync())).EnsureOk();

        return list.Response.GetProperty("sessions").EnumerateArray()
            .Single(session => session.GetProperty("partialToken").GetString() == token[..16]);
    }
}
