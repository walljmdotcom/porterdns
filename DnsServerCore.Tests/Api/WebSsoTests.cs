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
/// Single sign-on for the new web UI: /api/v1/auth/oidc/start, and the shared /sso/callback giving a sign-in that
/// started there a web UI session. The provider is a <see cref="FakeIdentityProvider"/> on loopback.
/// </summary>
public sealed class WebSsoTests : IClassFixture<OidcSignInTests.Running>
{
    private const string Start = "/api/v1/auth/oidc/start";

    private readonly WebServiceHarness _web;
    private readonly FakeIdentityProvider _idp;

    public WebSsoTests(OidcSignInTests.Running running)
    {
        _web = running.Harness;
        _idp = running.Provider;
    }

    [Fact]
    public async Task Start_GoesToKeycloak_AndTheCallbackReturnsWithAWebUiSession()
    {
        using OidcSignInTests.Browser browser = new(_web.BaseAddress);
        OidcSignInTests.Challenge challenge = await browser.StartAsync(Start + "?return=/zones");
        _idp.NextIdToken = _idp.CreateIdToken(challenge.Nonce, subject: "web-sso");

        HttpResponseMessage callback = await browser.CallbackAsync(challenge.State, "code-web");

        Assert.Equal(_idp.AuthorizeEndpoint.AbsoluteUri, challenge.Location.GetLeftPart(UriPartial.Path));
        Assert.Equal(new Uri(_web.BaseAddress, "sso/callback").AbsoluteUri, challenge.Query["redirect_uri"]);
        Assert.Equal(HttpStatusCode.Redirect, callback.StatusCode);
        Assert.Equal("/zones", callback.Headers.Location?.OriginalString);
        List<(string Name, string Value)> cookies = OidcSignInTests.Browser.SetCookies(callback);
        Assert.DoesNotContain(cookies, static cookie => cookie.Name == "token");
        string session = Assert.Single(cookies, static cookie => cookie.Name == WebServiceHarness.WebCookie).Value;

        V1Reply me = (await _web.V1Async(HttpMethod.Get, "me", session: session)).Expect(HttpStatusCode.OK);
        Assert.Equal("web-sso@example.test", me.Json.GetProperty("username").GetString());
        Assert.Equal("keycloak", me.Json.GetProperty("type").GetString());
        UserSession stored = _web.AuthManager.Sessions.Single(
            static s => s.Type == UserSessionType.Web && s.User?.Username == "web-sso@example.test"
        );
        Assert.Equal(WebSignInMethod.Keycloak, stored.SignInMethod);
    }

    [Fact]
    public async Task Start_WithNoReturnPath_ReturnsToTheWebUi()
    {
        using OidcSignInTests.Browser browser = new(_web.BaseAddress);
        OidcSignInTests.Challenge challenge = await browser.StartAsync(Start);
        _idp.NextIdToken = _idp.CreateIdToken(challenge.Nonce, subject: "web-sso-default");

        HttpResponseMessage callback = await browser.CallbackAsync(challenge.State, "code-web-default");

        Assert.Equal("/", callback.Headers.Location?.OriginalString);
    }

    [Fact]
    public async Task ABadIdToken_ReturnsToTheWebUiWithTheError()
    {
        using OidcSignInTests.Browser browser = new(_web.BaseAddress);
        OidcSignInTests.Challenge challenge = await browser.StartAsync(Start + "?return=/");
        _idp.NextIdToken = _idp.CreateIdToken("not-the-nonce", "web-sso-bad");

        HttpResponseMessage callback = await browser.CallbackAsync(challenge.State, "code-web-bad");

        Assert.Equal(
            "/#error=SSO%20authentication%20failed.%20Please%20try%20again.",
            callback.Headers.Location?.OriginalString
        );
        Assert.DoesNotContain(
            OidcSignInTests.Browser.SetCookies(callback),
            static cookie => cookie.Name == WebServiceHarness.WebCookie
        );
    }

    [Theory]
    [InlineData("//evil.example/")]
    [InlineData("https://evil.example/")]
    [InlineData("evil.example")]
    [InlineData("/zones//evil.example")]
    [InlineData("/zones/../api/v1/me")]
    [InlineData("/zones/%2e%2e/api")]
    [InlineData("/\\evil")]
    [InlineData("/zones/\\evil")]
    [InlineData("/api/v1/me")]
    [InlineData("/API")]
    [InlineData("/sso/callback")]
    [InlineData("")]
    public async Task Start_RefusesAReturnPathOutsideTheWebUi(string returnPath)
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
/// The claims step of a web UI SSO sign-in, which runs after the OIDC handler has validated the provider's tokens.
/// </summary>
public sealed class WebSsoClaimsTests : IClassFixture<RunningWebService>
{
    private readonly WebServiceHarness _web;

    public WebSsoClaimsTests(RunningWebService running)
    {
        _web = running.Harness;
    }

    [Fact]
    public async Task AMappedUser_GetsAWebUiSessionInTheirGroup()
    {
        Configure(onlyMappedUsers: true);

        SsoOutcome outcome = await _web.FinishSsoLoginAsync(
            "/settings",
            new Claim("sub", "sub-web-mapped"),
            new Claim("email", "web-mapped@example.test"),
            new Claim("groups", "dns-admins")
        );

        Assert.Null(outcome.Error);
        Assert.Equal("/settings", outcome.Location);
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
        Configure(onlyMappedUsers: true);
        Claim subject = new("sub", "sub-web-lost-group");
        Claim email = new("email", "web-lost-group@example.test");
        SsoOutcome first = await _web.FinishSsoLoginAsync(subject, email, new Claim("groups", "dns-admins"));
        Assert.Null(first.Error);

        SsoOutcome outcome = await _web.FinishSsoLoginAsync(subject, email, new Claim("groups", "not-mapped"));

        Assert.StartsWith("/#error=", outcome.Location, StringComparison.Ordinal);
        Assert.StartsWith(
            "SSO authentication succeeded but sign in is restricted only to members of mapped groups.",
            outcome.Error
        );
        Assert.Null(outcome.Token);
    }

    private void Configure(bool onlyMappedUsers) =>
        _web.ConfigureSso(allowSignup: true, onlyMappedUsers, ("dns-admins", "DNS Administrators"));
}
