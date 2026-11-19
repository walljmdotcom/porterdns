using System;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using DnsServerCore.Tests.Auth;
using Xunit;

namespace DnsServerCore.Tests.Api;

/// <summary>
/// The Origin check on state-changing /api/v1 requests. Any *.home host is same-site to the console, so SameSite
/// alone lets a page on another home host send the cookie; the Origin check is what refuses it. The test client
/// connects from loopback, which the harness's config trusts as a proxy, so forwarded headers apply.
/// </summary>
public sealed class CsrfTests : IClassFixture<RunningWebService>
{
    private readonly WebServiceHarness _web;

    public CsrfTests(RunningWebService running)
    {
        _web = running.Harness;
    }

    [Theory]
    [InlineData("same-origin", true)]
    [InlineData("missing", false)]
    [InlineData("null", false)]
    [InlineData("two-origins", false)]
    [InlineData("another-site", false)]
    [InlineData("another-port", false)]
    [InlineData("https-instead-of-http", false)]
    [InlineData("origin-with-a-path", false)]
    [InlineData("same-home-host", true)]
    [InlineData("same-home-host-in-capitals", true)]
    [InlineData("another-home-host", false)]
    [InlineData("forwarded", true)]
    [InlineData("forwarded-through-two-proxies", true)]
    [InlineData("forwarded-but-origin-is-the-direct-address", false)]
    public async Task StateChangingRequests_NeedTheConsolesOrigin(string scenario, bool accepted)
    {
        string user = await _web.CreateUserAsync("csrf-" + scenario);
        string session = await _web.ConsoleSignInAsync(user);
        int port = _web.BaseAddress.Port;
        string portText = port.ToString(CultureInfo.InvariantCulture);
        string otherPort = (port + 1).ToString(CultureInfo.InvariantCulture);

        V1Reply signOut = await _web.V1Async(
            HttpMethod.Post,
            "auth/sign-out",
            session: session,
            configure: request =>
            {
                request.Headers.Remove("Origin");
                switch (scenario)
                {
                    case "same-origin":
                        request.Headers.Add("Origin", _web.Origin);
                        break;
                    case "null":
                        request.Headers.Add("Origin", "null");
                        break;
                    case "two-origins":
                        request.Headers.Add("Origin", [_web.Origin, _web.Origin]);
                        break;
                    case "another-site":
                        request.Headers.Add("Origin", "http://evil.example");
                        break;
                    case "another-port":
                        request.Headers.Add("Origin", "http://127.0.0.1:" + otherPort);
                        break;
                    case "https-instead-of-http":
                        request.Headers.Add("Origin", "https://127.0.0.1:" + portText);
                        break;
                    case "origin-with-a-path":
                        request.Headers.Add("Origin", _web.Origin + "/console/");
                        break;
                    case "same-home-host":
                        request.Headers.Host = "porter.home:" + portText;
                        request.Headers.Add("Origin", "http://porter.home:" + portText);
                        break;
                    case "same-home-host-in-capitals":
                        request.Headers.Host = "porter.home:" + portText;
                        request.Headers.Add("Origin", "HTTP://PORTER.HOME:" + portText);
                        break;
                    case "another-home-host":
                        request.Headers.Host = "porter.home:" + portText;
                        request.Headers.Add("Origin", "http://printer.home:" + portText);
                        break;
                    case "forwarded":
                        request.Headers.Add("X-Forwarded-Proto", "https");
                        request.Headers.Add("X-Forwarded-Host", "porter.home");
                        request.Headers.Add("Origin", "https://porter.home");
                        break;
                    case "forwarded-through-two-proxies":
                        request.Headers.Add("X-Forwarded-Proto", "https, http");
                        request.Headers.Add("X-Forwarded-Host", "porter.home, caddy.internal");
                        request.Headers.Add("Origin", "https://porter.home");
                        break;
                    case "forwarded-but-origin-is-the-direct-address":
                        request.Headers.Add("X-Forwarded-Proto", "https");
                        request.Headers.Add("X-Forwarded-Host", "porter.home");
                        request.Headers.Add("Origin", _web.Origin);
                        break;
                }
            }
        );

        V1Reply me = await _web.V1Async(HttpMethod.Get, "me", session: session);

        if (accepted)
        {
            signOut.Expect(HttpStatusCode.NoContent);
            me.Expect(HttpStatusCode.Unauthorized);
        }
        else
        {
            signOut.Expect(HttpStatusCode.Forbidden, "csrf-rejected");
            ProblemDetailsTests.AssertProblemShape(signOut);
            me.Expect(HttpStatusCode.OK);
        }
    }

    /// <summary>Sign-in is checked too, so a page on another host can't sign the browser in to its account.</summary>
    [Fact]
    public async Task SignIn_FromAnotherHomeHost_IsRefused()
    {
        string user = await _web.CreateUserAsync("csrf-sign-in");
        string port = _web.BaseAddress.Port.ToString(CultureInfo.InvariantCulture);

        V1Reply reply = await _web.V1Async(
            HttpMethod.Post,
            "auth/local",
            new { username = user, password = WebServiceHarness.UserPassword },
            configure: request =>
            {
                request.Headers.Remove("Origin");
                request.Headers.Host = "porter.home:" + port;
                request.Headers.Add("Origin", "http://printer.home:" + port);
            }
        );

        reply.Expect(HttpStatusCode.Forbidden, "csrf-rejected");
        Assert.Empty(reply.SetCookies);
    }

    [Theory]
    [InlineData("PUT", "me/password")]
    [InlineData("DELETE", "me")]
    [InlineData("PATCH", "me")]
    public async Task EveryStateChangingMethod_IsChecked(string method, string path)
    {
        string user = await _web.CreateUserAsync("csrf-" + method.ToLowerInvariant());
        string session = await _web.ConsoleSignInAsync(user);

        V1Reply reply = await _web.V1Async(
            new HttpMethod(method),
            path,
            new { currentPassword = WebServiceHarness.UserPassword, newPassword = "csrf-new-password" },
            session,
            configure: static request => request.Headers.Remove("Origin")
        );

        reply.Expect(HttpStatusCode.Forbidden, "csrf-rejected");

        // The password didn't change.
        await _web.ConsoleSignInAsync(user);
    }

    [Fact]
    public async Task Get_NeedsNoOrigin()
    {
        string user = await _web.CreateUserAsync("csrf-get");
        string session = await _web.ConsoleSignInAsync(user);

        V1Reply me = await _web.V1Async(
            HttpMethod.Get,
            "me",
            session: session,
            configure: static request => request.Headers.Remove("Origin")
        );

        me.Expect(HttpStatusCode.OK);
    }
}
