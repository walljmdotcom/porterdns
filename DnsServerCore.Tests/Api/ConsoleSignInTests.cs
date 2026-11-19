using System;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Claims;
using System.Threading.Tasks;
using DnsServerCore.Auth;
using DnsServerCore.Tests.Auth;
using Xunit;

namespace DnsServerCore.Tests.Api;

/// <summary>
/// Console sign-in for local users through /api/v1/auth/local, sign-out, and the session cookie. Each test that
/// fails a sign-in on purpose sends its own client address, so the failures don't lock out other tests.
/// </summary>
public sealed class ConsoleSignInTests : IClassFixture<RunningWebService>
{
    private readonly WebServiceHarness _web;

    public ConsoleSignInTests(RunningWebService running)
    {
        _web = running.Harness;
    }

    /// <summary>
    /// Over plain HTTP the browser would drop a Secure cookie; this checks the attributes the server sends.
    /// </summary>
    [Fact]
    public async Task SignIn_SetsAnHttpOnlySecureLaxHostCookie()
    {
        string user = await _web.CreateUserAsync("cookie-attributes");

        V1Reply reply = await SignInAsync(user, WebServiceHarness.UserPassword);

        reply.Expect(HttpStatusCode.NoContent);
        Assert.Null(reply.Body);
        string line = Assert.Single(reply.SetCookies);
        string[] parts = [.. line.Split(';').Select(static part => part.Trim())];
        Assert.Matches("^__Host-porter-session=[A-Za-z0-9_-]{43}$", parts[0]);
        string[] attributes = [.. parts.Skip(1).Select(static part => part.ToLowerInvariant())];
        Assert.Equal(["httponly", "path=/", "samesite=lax", "secure"], attributes.Order());
    }

    [Fact]
    public async Task EachSignIn_IssuesANewId()
    {
        string user = await _web.CreateUserAsync("new-id");

        string first = await _web.ConsoleSignInAsync(user);
        string second = await _web.ConsoleSignInAsync(user);

        Assert.NotEqual(first, second);
        (await _web.V1Async(HttpMethod.Get, "me", session: first)).Expect(HttpStatusCode.OK);
        (await _web.V1Async(HttpMethod.Get, "me", session: second)).Expect(HttpStatusCode.OK);
    }

    [Fact]
    public async Task SigningInAgain_EndsTheSessionTheBrowserHad()
    {
        string user = await _web.CreateUserAsync("sign-in-again");
        string first = await _web.ConsoleSignInAsync(user);

        V1Reply again = await SignInAsync(user, WebServiceHarness.UserPassword, session: first);

        again.Expect(HttpStatusCode.NoContent);
        Assert.NotNull(again.SessionCookie);
        (await _web.V1Async(HttpMethod.Get, "me", session: first)).Expect(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task RightPassword_SignsIn_AndMeNamesTheUser()
    {
        string user = await _web.CreateUserAsync("console-right");

        string session = await _web.ConsoleSignInAsync("CONSOLE-Right");

        V1Reply me = (await _web.V1Async(HttpMethod.Get, "me", session: session)).Expect(HttpStatusCode.OK);
        Assert.Equal(user, me.Json.GetProperty("username").GetString());
    }

    [Theory]
    [InlineData("wrong-password", 1)]
    [InlineData("unknown-user", 2)]
    [InlineData("sso-user", 3)]
    public async Task BadCredentials_AreRefusedAlike(string scenario, int client)
    {
        string username = scenario switch
        {
            "wrong-password" => await _web.CreateUserAsync("console-wrong"),
            "unknown-user" => "console-nobody",
            _ => await SsoUserAsync("console-sso@example.test"),
        };
        string password = scenario == "wrong-password" ? "not-the-password" : WebServiceHarness.UserPassword;

        V1Reply reply = await SignInAsync(username, password, Client(client));

        reply.Expect(HttpStatusCode.Unauthorized, "invalid-credentials");
        ProblemDetailsTests.AssertProblemShape(reply, "attemptsLeft");
        Assert.Equal(4, reply.Json.GetProperty("attemptsLeft").GetInt32());
        Assert.Empty(reply.SetCookies);
    }

    [Fact]
    public async Task DisabledUser_IsToldSoOnlyWithTheRightPassword()
    {
        string user = await _web.CreateUserAsync("console-disabled");
        (await _web.SetUserAsync(user, ("disabled", "true"))).EnsureOk();

        V1Reply right = await SignInAsync(user, WebServiceHarness.UserPassword, Client(10));
        V1Reply wrong = await SignInAsync(user, "not-the-password", Client(10));

        right.Expect(HttpStatusCode.Forbidden, "account-disabled");
        wrong.Expect(HttpStatusCode.Unauthorized, "invalid-credentials");
        Assert.Empty(right.SetCookies);
    }

    [Fact]
    public async Task FiveFailures_LockTheAddressForFiveMinutes_EvenForTheRightPassword()
    {
        string user = await _web.CreateUserAsync("console-locked");
        IPAddress client = Client(20);

        int[] attemptsLeft = new int[5];
        for (int i = 0; i < attemptsLeft.Length; i++)
        {
            V1Reply failure = (await SignInAsync(user, "not-the-password", client))
                .Expect(HttpStatusCode.Unauthorized, "invalid-credentials");
            attemptsLeft[i] = failure.Json.GetProperty("attemptsLeft").GetInt32();
        }

        V1Reply locked = await SignInAsync(user, WebServiceHarness.UserPassword, client);
        V1Reply elsewhere = await SignInAsync(user, WebServiceHarness.UserPassword, Client(21));

        Assert.Equal([4, 3, 2, 1, 0], attemptsLeft);
        locked.Expect(HttpStatusCode.TooManyRequests, "locked-out");
        ProblemDetailsTests.AssertProblemShape(locked, "retryAfterSeconds");
        int retryAfter = locked.Json.GetProperty("retryAfterSeconds").GetInt32();
        Assert.InRange(retryAfter, 290, 300);
        Assert.Equal(retryAfter.ToString(CultureInfo.InvariantCulture), locked.Header("Retry-After"));
        Assert.Empty(locked.SetCookies);
        elsewhere.Expect(HttpStatusCode.NoContent);
    }

    /// <summary>Both APIs sign in through one check, so failures in either count toward one lockout.</summary>
    [Fact]
    public async Task FailuresThroughTheOldAndNewSignIn_CountTogether()
    {
        string user = await _web.CreateUserAsync("console-shared-count");
        IPAddress client = Client(22);

        for (int i = 0; i < 3; i++)
            await _web.LoginAsync(user, "not-the-password", client: client);

        V1Reply fourth = await SignInAsync(user, "not-the-password", client);
        await SignInAsync(user, "not-the-password", client);
        V1Reply locked = await SignInAsync(user, WebServiceHarness.UserPassword, client);
        ApiReply oldLocked = await _web.LoginAsync(user, WebServiceHarness.UserPassword, client: client);

        Assert.Equal(1, fourth.Json.GetProperty("attemptsLeft").GetInt32());
        locked.Expect(HttpStatusCode.TooManyRequests, "locked-out");
        oldLocked.AssertError("Max limit of 5 attempts exceeded. Access blocked for 300 seconds.");
    }

    [Fact]
    public async Task ASuccessfulSignIn_ResetsTheFailureCount()
    {
        string user = await _web.CreateUserAsync("console-reset");
        IPAddress client = Client(23);

        for (int i = 0; i < 4; i++)
            await SignInAsync(user, "not-the-password", client);

        (await SignInAsync(user, WebServiceHarness.UserPassword, client)).Expect(HttpStatusCode.NoContent);
        V1Reply next = await SignInAsync(user, "not-the-password", client);

        Assert.Equal(4, next.Json.GetProperty("attemptsLeft").GetInt32());
    }

    [Fact]
    public async Task WithTwoFactor_ACodeIsAskedFor_ThenSignsIn()
    {
        string user = await _web.CreateUserAsync("console-totp");
        string secret = await _web.EnableTwoFactorAsync(user);

        V1Reply withoutCode = await SignInAsync(user, WebServiceHarness.UserPassword);
        V1Reply withCode = await SignInAsync(user, WebServiceHarness.UserPassword, totp: Totp.Step(secret, 0));

        withoutCode.Expect(HttpStatusCode.Unauthorized, "totp-required");
        ProblemDetailsTests.AssertProblemShape(withoutCode);
        Assert.Empty(withoutCode.SetCookies);
        withCode.Expect(HttpStatusCode.NoContent);
        V1Reply me = await _web.V1Async(HttpMethod.Get, "me", session: withCode.SessionCookie);
        Assert.True(me.Expect(HttpStatusCode.OK).Json.GetProperty("totpEnabled").GetBoolean());
    }

    /// <summary>A code from one step either side of now works; two steps away doesn't.</summary>
    [Theory]
    [InlineData(-10, false, 30)]
    [InlineData(-2, false, 31)]
    [InlineData(-1, true, 32)]
    [InlineData(0, true, 33)]
    [InlineData(1, true, 34)]
    [InlineData(2, false, 35)]
    public async Task ACode_WorksOnlyWithinOneStepOfNow(int steps, bool accepted, int client)
    {
        string user = await _web.CreateUserAsync("console-totp-step" + client.ToString(CultureInfo.InvariantCulture));
        string secret = await _web.EnableTwoFactorAsync(user);
        await Totp.AwayFromAStepBoundaryAsync();

        string code = Totp.Step(secret, steps);

        V1Reply reply = await SignInAsync(user, WebServiceHarness.UserPassword, Client(client), code);

        if (accepted)
            reply.Expect(HttpStatusCode.NoContent);
        else
            reply.Expect(HttpStatusCode.Unauthorized, "invalid-credentials");
    }

    [Fact]
    public async Task ACode_WorksOnce_InEitherApi()
    {
        string user = await _web.CreateUserAsync("console-totp-once");
        string secret = await _web.EnableTwoFactorAsync(user);
        await Totp.AwayFromAStepBoundaryAsync();
        string code = Totp.Step(secret, 0);

        V1Reply first = await SignInAsync(user, WebServiceHarness.UserPassword, totp: code);
        V1Reply again = await SignInAsync(user, WebServiceHarness.UserPassword, Client(40), code);
        ApiReply oldApi = await _web.LoginAsync(user, WebServiceHarness.UserPassword, code, Client(40));

        first.Expect(HttpStatusCode.NoContent);
        again.Expect(HttpStatusCode.Unauthorized, "invalid-credentials");
        Assert.Equal(4, again.Json.GetProperty("attemptsLeft").GetInt32());
        oldApi.AssertError("Invalid time-based one-time password (TOTP) was attempted for user: " + user);
    }

    /// <summary>Once a code is used, one from an earlier step is refused even while it is still near now.</summary>
    [Fact]
    public async Task AnEarlierCode_AfterALaterOne_IsRefused()
    {
        string user = await _web.CreateUserAsync("console-totp-earlier");
        string secret = await _web.EnableTwoFactorAsync(user);
        await Totp.AwayFromAStepBoundaryAsync();

        V1Reply later = await SignInAsync(user, WebServiceHarness.UserPassword, totp: Totp.Step(secret, 1));
        V1Reply earlier = await SignInAsync(user, WebServiceHarness.UserPassword, Client(41), Totp.Step(secret, 0));

        later.Expect(HttpStatusCode.NoContent);
        earlier.Expect(HttpStatusCode.Unauthorized, "invalid-credentials");
    }

    [Fact]
    public async Task SignOut_EndsTheSessionAndClearsTheCookie()
    {
        string user = await _web.CreateUserAsync("console-sign-out");
        string session = await _web.ConsoleSignInAsync(user);

        V1Reply signOut = await _web.V1Async(HttpMethod.Post, "auth/sign-out", session: session);
        V1Reply me = await _web.V1Async(HttpMethod.Get, "me", session: session);
        V1Reply again = await _web.V1Async(HttpMethod.Post, "auth/sign-out", session: session);

        signOut.Expect(HttpStatusCode.NoContent);
        AssertCleared(signOut);
        Assert.DoesNotContain(_web.AuthManager.Sessions, static s => s.User?.Username == "console-sign-out");
        me.Expect(HttpStatusCode.Unauthorized, "unauthenticated");
        again.Expect(HttpStatusCode.Unauthorized, "unauthenticated");
    }

    [Theory]
    [InlineData("not-a-session-id")]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=")]
    public async Task AnUnknownOrMalformedCookie_IsUnauthenticatedAndCleared(string cookie)
    {
        V1Reply reply = await _web.V1Async(HttpMethod.Get, "me", session: cookie);

        reply.Expect(HttpStatusCode.Unauthorized, "unauthenticated");
        AssertCleared(reply);
    }

    /// <summary>
    /// The server stores a console session under its ID's hash. Neither the ID nor the hash works as an old-API
    /// token, and an old-API token doesn't work as a console cookie.
    /// </summary>
    [Fact]
    public async Task ConsoleSessionsAndOldTokens_DontStandInForEachOther()
    {
        string user = await _web.CreateUserAsync("console-not-token");
        string session = await _web.ConsoleSignInAsync(user);
        string storedKey = _web.AuthManager.Sessions
            .Single(static s => s.Type == UserSessionType.Console && s.User?.Username == "console-not-token")
            .Token;
        string oldToken = await _web.SignInAsync(user);

        Assert.Equal("invalid-token", (await _web.CallAsync("/api/user/session/get", session)).Status);
        Assert.Equal("invalid-token", (await _web.CallAsync("/api/user/session/get", storedKey)).Status);
        (await _web.V1Async(HttpMethod.Get, "me", session: oldToken)).Expect(HttpStatusCode.Unauthorized);
        (await _web.V1Async(HttpMethod.Get, "me", session: session)).Expect(HttpStatusCode.OK);
    }

    [Fact]
    public async Task StoredSessions_KeepTheHashMethodAndTimes_NotTheId()
    {
        string user = await _web.CreateUserAsync("console-stored");
        DateTime before = DateTime.UtcNow.AddSeconds(-1);
        string session = await _web.ConsoleSignInAsync(user);

        UserSession stored = _web.AuthManager.Sessions.Single(static s => s.User?.Username == "console-stored");

        Assert.Equal(UserSessionType.Console, stored.Type);
        Assert.Equal(ConsoleSignInMethod.Local, stored.SignInMethod);
        Assert.InRange(stored.CreatedAt, before, DateTime.UtcNow);
        Assert.Matches("^[0-9a-f]{64}$", stored.Token);
        Assert.DoesNotContain(session, stored.Token, StringComparison.Ordinal);
    }

    private static IPAddress Client(int host) =>
        IPAddress.Parse("203.0.113." + host.ToString(CultureInfo.InvariantCulture));

    private static void AssertCleared(V1Reply reply)
    {
        string line = reply.SessionSetCookie ?? throw new InvalidOperationException("The cookie wasn't cleared.");
        Assert.StartsWith(WebServiceHarness.ConsoleCookie + "=;", line, StringComparison.Ordinal);
        Assert.Contains("expires=Thu, 01 Jan 1970", line, StringComparison.OrdinalIgnoreCase);
        Assert.Null(reply.SessionCookie);
    }

    private Task<V1Reply> SignInAsync(
        string username,
        string password,
        IPAddress? client = null,
        string? totp = null,
        string? session = null
    ) =>
        _web.V1Async(HttpMethod.Post, "auth/local", new { username, password, totp }, session, client);

    /// <summary>A user that SSO created, who has no password to sign in with.</summary>
    private async Task<string> SsoUserAsync(string email)
    {
        (await _web.CallAsync(
            "/api/admin/sso/set",
            await _web.AdminTokenAsync(),
            ("ssoAllowSignup", "true"),
            ("ssoAllowSignupOnlyForMappedUsers", "false")
        )).EnsureOk();

        SsoOutcome outcome = await _web.FinishSsoLoginAsync(
            new Claim("sub", "sub-" + email),
            new Claim("email", email)
        );
        Assert.Null(outcome.Error);
        return email;
    }
}
