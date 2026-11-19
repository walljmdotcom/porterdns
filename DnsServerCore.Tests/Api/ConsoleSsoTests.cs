using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Claims;
using System.Text.Json;
using System.Threading.Tasks;
using DnsServerCore.Auth;
using DnsServerCore.Tests.Auth;
using DnsServerCore.Tests.EndToEnd;
using Xunit;

namespace DnsServerCore.Tests.Api;

/// <summary>
/// Single sign-on for the new console: /api/v1/auth/oidc/start, and the shared /sso/callback giving a sign-in that
/// started there a console session. The provider is a <see cref="FakeIdentityProvider"/> on loopback.
/// </summary>
public sealed class ConsoleSsoTests : IClassFixture<OidcSignInTests.Running>
{
    private const string Start = "/api/v1/auth/oidc/start";

    private readonly WebServiceHarness _web;
    private readonly FakeIdentityProvider _idp;

    public ConsoleSsoTests(OidcSignInTests.Running running)
    {
        _web = running.Harness;
        _idp = running.Provider;
    }

    [Fact]
    public async Task Start_GoesToKeycloak_AndTheCallbackReturnsWithAConsoleSession()
    {
        using OidcSignInTests.Browser browser = new(_web.BaseAddress);
        OidcSignInTests.Challenge challenge = await browser.StartAsync(Start + "?return=/console/zones");
        _idp.NextIdToken = _idp.CreateIdToken(challenge.Nonce, subject: "console-sso");

        HttpResponseMessage callback = await browser.CallbackAsync(challenge.State, "code-console");

        Assert.Equal(_idp.AuthorizeEndpoint.AbsoluteUri, challenge.Location.GetLeftPart(UriPartial.Path));
        Assert.Equal(new Uri(_web.BaseAddress, "sso/callback").AbsoluteUri, challenge.Query["redirect_uri"]);
        Assert.Equal(HttpStatusCode.Redirect, callback.StatusCode);
        Assert.Equal("/console/zones", callback.Headers.Location?.OriginalString);
        List<(string Name, string Value)> cookies = OidcSignInTests.Browser.SetCookies(callback);
        Assert.DoesNotContain(cookies, static cookie => cookie.Name == "token");
        string session = Assert.Single(cookies, static cookie => cookie.Name == WebServiceHarness.ConsoleCookie).Value;

        V1Reply me = (await _web.V1Async(HttpMethod.Get, "me", session: session)).Expect(HttpStatusCode.OK);
        Assert.Equal("console-sso@example.test", me.Json.GetProperty("username").GetString());
        Assert.Equal("keycloak", me.Json.GetProperty("type").GetString());
        UserSession stored = _web.AuthManager.Sessions.Single(
            static s => s.Type == UserSessionType.Console && s.User?.Username == "console-sso@example.test"
        );
        Assert.Equal(ConsoleSignInMethod.Keycloak, stored.SignInMethod);
    }

    [Fact]
    public async Task Start_WithNoReturnPath_ReturnsToTheConsole()
    {
        using OidcSignInTests.Browser browser = new(_web.BaseAddress);
        OidcSignInTests.Challenge challenge = await browser.StartAsync(Start);
        _idp.NextIdToken = _idp.CreateIdToken(challenge.Nonce, subject: "console-sso-default");

        HttpResponseMessage callback = await browser.CallbackAsync(challenge.State, "code-console-default");

        Assert.Equal("/console/", callback.Headers.Location?.OriginalString);
    }

    [Fact]
    public async Task ABadIdToken_ReturnsToTheConsoleWithTheError()
    {
        using OidcSignInTests.Browser browser = new(_web.BaseAddress);
        OidcSignInTests.Challenge challenge = await browser.StartAsync(Start + "?return=/console/");
        _idp.NextIdToken = _idp.CreateIdToken("not-the-nonce", "console-sso-bad");

        HttpResponseMessage callback = await browser.CallbackAsync(challenge.State, "code-console-bad");

        Assert.Equal(
            "/console/#error=SSO%20authentication%20failed.%20Please%20try%20again.",
            callback.Headers.Location?.OriginalString
        );
        Assert.DoesNotContain(
            OidcSignInTests.Browser.SetCookies(callback),
            static cookie => cookie.Name == WebServiceHarness.ConsoleCookie
        );
    }

    [Theory]
    [InlineData("/")]
    [InlineData("/elsewhere")]
    [InlineData("/console")]
    [InlineData("//evil.example/console/")]
    [InlineData("https://evil.example/console/")]
    [InlineData("/console//evil.example")]
    [InlineData("/console/../api/v1/me")]
    [InlineData("/console/%2e%2e/api")]
    [InlineData("/console/\\evil")]
    [InlineData("")]
    public async Task Start_RefusesAReturnPathOutsideTheConsole(string returnPath)
    {
        string path = "auth/oidc/start?return=" + Uri.EscapeDataString(returnPath);

        V1Reply reply = await _web.V1Async(HttpMethod.Get, path);

        reply.Expect(HttpStatusCode.BadRequest, "bad-request");
    }

    [Fact]
    public async Task Start_WhenKeycloakCantBeReached_IsUnavailable()
    {
        Uri closed = new("http://127.0.0.1:" + LoopbackPorts.Free().ToString(CultureInfo.InvariantCulture) + "/");
        await using WebServiceHarness web = await WebServiceHarness.StartAsync(
            auth => OidcSignInTests.Configure(auth, closed)
        );

        V1Reply reply = await web.V1Async(HttpMethod.Get, "auth/oidc/start");

        reply.Expect(HttpStatusCode.ServiceUnavailable, "unavailable");
        ProblemDetailsTests.AssertProblemShape(reply);
    }

    [Fact]
    public async Task Start_WhenSsoIsOff_IsUnavailable()
    {
        await using WebServiceHarness web = await WebServiceHarness.StartAsync();

        V1Reply reply = await web.V1Async(HttpMethod.Get, "auth/oidc/start");

        reply.Expect(HttpStatusCode.ServiceUnavailable, "unavailable");
    }
}

/// <summary>
/// The claims step of a console SSO sign-in, which runs after the OIDC handler has validated the provider's
/// tokens. It is shared with the old console, so the group-map rules are the same.
/// </summary>
public sealed class ConsoleSsoClaimsTests : IClassFixture<RunningWebService>
{
    private readonly WebServiceHarness _web;

    public ConsoleSsoClaimsTests(RunningWebService running)
    {
        _web = running.Harness;
    }

    [Fact]
    public async Task AMappedUser_GetsAConsoleSessionInTheirGroup()
    {
        await ConfigureAsync(onlyMappedUsers: true);

        SsoOutcome outcome = await _web.FinishConsoleSsoLoginAsync(
            "/console/settings",
            new Claim("sub", "sub-console-mapped"),
            new Claim("email", "console-mapped@example.test"),
            new Claim("groups", "dns-admins")
        );

        Assert.Null(outcome.Error);
        Assert.Equal("/console/settings", outcome.Location);
        JsonElement me = (await _web.V1Async(HttpMethod.Get, "me", session: outcome.Token))
            .Expect(HttpStatusCode.OK)
            .Json;
        Assert.Equal("keycloak", me.GetProperty("type").GetString());
        Assert.Equal(
            ["DNS Administrators", "Everyone"],
            me.GetProperty("groups").EnumerateArray().Select(static group => group.GetString())
        );
        Assert.True(me.GetProperty("permissions").GetProperty("settings").GetProperty("modify").GetBoolean());
    }

    [Fact]
    public async Task AReturningUserInNoMappedGroup_IsRefused()
    {
        await ConfigureAsync(onlyMappedUsers: true);
        Claim subject = new("sub", "sub-console-lost-group");
        Claim email = new("email", "console-lost-group@example.test");
        SsoOutcome first = await _web.FinishConsoleSsoLoginAsync(
            "/console/",
            subject,
            email,
            new Claim("groups", "dns-admins")
        );
        Assert.Null(first.Error);

        SsoOutcome outcome = await _web.FinishConsoleSsoLoginAsync(
            "/console/",
            subject,
            email,
            new Claim("groups", "not-mapped")
        );

        Assert.StartsWith("/console/#error=", outcome.Location, StringComparison.Ordinal);
        Assert.StartsWith(
            "SSO authentication succeeded but sign in is restricted only to members of mapped groups.",
            outcome.Error
        );
        Assert.Null(outcome.Token);
    }

    private async Task ConfigureAsync(bool onlyMappedUsers)
    {
        (await _web.CallAsync(
            "/api/admin/sso/set",
            await _web.AdminTokenAsync(),
            ("ssoAllowSignup", "true"),
            ("ssoAllowSignupOnlyForMappedUsers", onlyMappedUsers ? "true" : "false"),
            ("ssoGroupMap", "dns-admins|DNS Administrators")
        )).EnsureOk();
    }
}
