using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading.Tasks;
using DnsServerCore.Auth;
using DnsServerCore.Tests.EndToEnd;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Primitives;
using Xunit;

namespace DnsServerCore.Tests.Auth;

/// <summary>
/// The OIDC steps before the claims step <see cref="SsoSignInTests"/> starts from: the redirect to the provider,
/// and the callback's checks of the state, the correlation cookie, and the ID token. The provider is a
/// <see cref="FakeIdentityProvider"/> on loopback, and the test plays the browser, carrying cookies by hand.
/// </summary>
public sealed class OidcSignInTests : IClassFixture<OidcSignInTests.Running>
{
    private const string AuthenticationFailed = "/#error=SSO%20authentication%20failed.%20Please%20try%20again.";
    private const string RemoteFailure =
        "/#error=SSO%20remote%20failure.%20Please%20contact%20your%20administrator.";
    private const string Correlation = ".AspNetCore.Correlation.";
    private const string Nonce = ".AspNetCore.OpenIdConnect.Nonce.";

    private readonly WebServiceHarness _web;
    private readonly FakeIdentityProvider _idp;

    public OidcSignInTests(Running running)
    {
        _web = running.Harness;
        _idp = running.Provider;
    }

    [Fact]
    public async Task SsoLogin_RedirectsToTheProviderWithTheClientCallbackScopesStateAndNonce()
    {
        using Browser browser = new(_web.BaseAddress);

        Challenge challenge = await browser.StartAsync();

        Assert.Equal(_idp.AuthorizeEndpoint.AbsoluteUri, challenge.Location.GetLeftPart(UriPartial.Path));
        Assert.Equal(FakeIdentityProvider.ClientId, challenge.Query["client_id"]);
        Assert.Equal(new Uri(_web.BaseAddress, "sso/callback").AbsoluteUri, challenge.Query["redirect_uri"]);
        Assert.Equal("code", challenge.Query["response_type"]);
        Assert.Equal("form_post", challenge.Query["response_mode"]);
        Assert.Equal(["email", "openid", "profile"], challenge.Query["scope"].ToString().Split(' ').Order());
        Assert.False(string.IsNullOrEmpty(challenge.Query["state"]));
        Assert.False(string.IsNullOrEmpty(challenge.Query["nonce"]));
        Assert.Contains(browser.CookieNames, static name => name.StartsWith(Correlation, StringComparison.Ordinal));
        Assert.Contains(browser.CookieNames, static name => name.StartsWith(Nonce, StringComparison.Ordinal));

        ApiReply status = await _web.CallAsync("/api/sso/status", null);
        Assert.True(status.Root.GetProperty("ssoEnabled").GetBoolean());
    }

    [Fact]
    public async Task CallbackWithAValidIdToken_SignsTheUserIn()
    {
        using Browser browser = new(_web.BaseAddress);
        Challenge challenge = await browser.StartAsync();
        _idp.NextIdToken = _idp.CreateIdToken(challenge.Nonce, subject: "oidc-valid");

        HttpResponseMessage callback = await browser.CallbackAsync(challenge.State, "code-valid");

        Assert.Equal(HttpStatusCode.Redirect, callback.StatusCode);
        Assert.Equal("/", callback.Headers.Location?.OriginalString);
        string token = Assert.Single(Browser.SetCookies(callback), static cookie => cookie.Name == "token").Value;
        ApiReply session = (await _web.CallAsync("/api/user/session/get", token)).EnsureOk();
        Assert.Equal("oidc-valid@example.test", session.Root.GetProperty("username").GetString());
    }

    [Theory]
    [InlineData("other-key")]
    [InlineData("wrong-audience")]
    [InlineData("wrong-issuer")]
    [InlineData("wrong-nonce")]
    [InlineData("expired")]
    public async Task CallbackWithABadIdToken_RedirectsWithTheAuthenticationError(string fault)
    {
        using Browser browser = new(_web.BaseAddress);
        using RSA otherKey = RSA.Create(2048);
        Challenge challenge = await browser.StartAsync();
        string subject = "oidc-" + fault;

        _idp.NextIdToken = fault switch
        {
            "other-key" => _idp.CreateIdToken(challenge.Nonce, subject, signingKey: otherKey),
            "wrong-audience" => _idp.CreateIdToken(challenge.Nonce, subject, audience: "someone-else"),
            "wrong-issuer" => _idp.CreateIdToken(challenge.Nonce, subject, issuer: "http://127.0.0.1:1/"),
            "wrong-nonce" => _idp.CreateIdToken("not-the-nonce", subject),
            "expired" => _idp.CreateIdToken(challenge.Nonce, subject, expires: DateTime.UtcNow.AddMinutes(-30)),
            _ => throw new ArgumentOutOfRangeException(nameof(fault)),
        };

        int redeemed = _idp.TokenRequests;

        HttpResponseMessage callback = await browser.CallbackAsync(challenge.State, "code-" + fault);

        Assert.Equal(redeemed + 1, _idp.TokenRequests);
        Assert.Equal(HttpStatusCode.Redirect, callback.StatusCode);
        Assert.Equal(AuthenticationFailed, callback.Headers.Location?.OriginalString);
        Assert.DoesNotContain(Browser.SetCookies(callback), static cookie => cookie.Name == "token");
        string email = subject + "@example.test";
        (await _web.GetUserAsync(email)).AssertError("No such user exists: " + email);
    }

    [Fact]
    public async Task CallbackWithAStateTheServerDidNotIssue_IsARemoteFailureAndRedeemsNoCode()
    {
        using Browser browser = new(_web.BaseAddress);
        await browser.StartAsync();
        int redeemed = _idp.TokenRequests;

        HttpResponseMessage callback = await browser.CallbackAsync("forged-state", "code-forged");

        Assert.Equal(HttpStatusCode.Redirect, callback.StatusCode);
        Assert.Equal(RemoteFailure, callback.Headers.Location?.OriginalString);
        Assert.Equal(redeemed, _idp.TokenRequests);
    }

    [Fact]
    public async Task CallbackWithoutTheCorrelationCookie_IsARemoteFailureAndRedeemsNoCode()
    {
        using Browser browser = new(_web.BaseAddress);
        Challenge challenge = await browser.StartAsync();
        browser.ForgetCookies(static name => name.StartsWith(Correlation, StringComparison.Ordinal));
        int redeemed = _idp.TokenRequests;

        HttpResponseMessage callback = await browser.CallbackAsync(challenge.State, "code-uncorrelated");

        Assert.Equal(RemoteFailure, callback.Headers.Location?.OriginalString);
        Assert.Equal(redeemed, _idp.TokenRequests);
    }

    [Fact]
    public async Task SsoLogin_WhenTheProviderCannotBeReached_RedirectsWithAnError()
    {
        Uri closed = new("http://127.0.0.1:" + LoopbackPorts.Free().ToString(CultureInfo.InvariantCulture) + "/");
        await using WebServiceHarness web = await WebServiceHarness.StartAsync(auth => Configure(auth, closed));
        using Browser browser = new(web.BaseAddress);

        HttpResponseMessage response = await browser.GetAsync("/sso/login");

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        string error = Uri.EscapeDataString("Failed to reach SSO provider. Please contact your administrator.");
        Assert.Equal("/#error=" + error, response.Headers.Location?.OriginalString);
    }

    internal static void Configure(AuthManager auth, Uri authority)
    {
        auth.SsoEnabled = true;
        auth.SsoAuthority = authority;
        auth.SsoClientId = FakeIdentityProvider.ClientId;
        auth.SsoClientSecret = FakeIdentityProvider.ClientSecret;
        auth.SsoAllowSignup = true;
        auth.SsoAllowSignupOnlyForMappedUsers = false;
    }

    internal readonly record struct Challenge(Uri Location, Dictionary<string, StringValues> Query)
    {
        public string State => Query["state"].ToString();

        public string Nonce => Query["nonce"].ToString();
    }

    /// <summary>
    /// An HTTP client that follows no redirects and keeps cookies itself. The OIDC cookies are marked Secure,
    /// which a cookie container would not send over plain HTTP.
    /// </summary>
    internal sealed class Browser : IDisposable
    {
        private readonly HttpClient _http;
        private readonly Dictionary<string, string> _cookies = new(StringComparer.Ordinal);

        public Browser(Uri baseAddress)
        {
            _http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
            {
                BaseAddress = baseAddress,
            };
        }

        public IEnumerable<string> CookieNames => _cookies.Keys;

        /// <param name="path">Where sign-in starts: the old console's /sso/login, or the new API's start.</param>
        public async Task<Challenge> StartAsync(string path = "/sso/login")
        {
            HttpResponseMessage response = await GetAsync(path);
            Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);

            Uri location = response.Headers.Location ?? throw new InvalidOperationException("No redirect.");
            return new Challenge(location, QueryHelpers.ParseQuery(location.Query));
        }

        public Task<HttpResponseMessage> GetAsync(string path) =>
            SendAsync(new HttpRequestMessage(HttpMethod.Get, path));

        public Task<HttpResponseMessage> CallbackAsync(string state, string code) =>
            SendAsync(new HttpRequestMessage(HttpMethod.Post, "/sso/callback")
            {
                Content = new FormUrlEncodedContent(
                    [KeyValuePair.Create("state", state), KeyValuePair.Create("code", code)]
                ),
            });

        public void ForgetCookies(Func<string, bool> which)
        {
            foreach (string name in _cookies.Keys.Where(which).ToList())
                _cookies.Remove(name);
        }

        public static List<(string Name, string Value)> SetCookies(HttpResponseMessage response)
        {
            List<(string Name, string Value)> cookies = [];
            if (!response.Headers.TryGetValues("Set-Cookie", out IEnumerable<string>? headers))
                return cookies;

            foreach (string header in headers)
            {
                string pair = header.Split(';')[0];
                int equals = pair.IndexOf('=', StringComparison.Ordinal);
                if (equals > 0)
                    cookies.Add((pair[..equals], pair[(equals + 1)..]));
            }

            return cookies;
        }

        public void Dispose() => _http.Dispose();

        private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request)
        {
            using (request)
            {
                if (_cookies.Count > 0)
                {
                    IEnumerable<string> pairs = _cookies.Select(static cookie => cookie.Key + "=" + cookie.Value);
                    request.Headers.Add("Cookie", string.Join("; ", pairs));
                }

                HttpResponseMessage response = await _http.SendAsync(request, TestContext.Current.CancellationToken);
                foreach ((string name, string value) in SetCookies(response))
                    _cookies[name] = value;

                return response;
            }
        }
    }

    public sealed class Running : IAsyncLifetime
    {
        private FakeIdentityProvider? _provider;
        private WebServiceHarness? _harness;

        internal FakeIdentityProvider Provider => _provider ?? throw new InvalidOperationException("Not initialized.");

        internal WebServiceHarness Harness => _harness ?? throw new InvalidOperationException("Not initialized.");

        public async ValueTask InitializeAsync()
        {
            _provider = await FakeIdentityProvider.StartAsync();
            Uri authority = _provider.Authority;
            _harness = await WebServiceHarness.StartAsync(auth => Configure(auth, authority));
        }

        public async ValueTask DisposeAsync()
        {
            if (_harness is not null)
                await _harness.DisposeAsync();

            if (_provider is not null)
                await _provider.DisposeAsync();
        }
    }
}
