using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Threading.Tasks;
using DnsServerCore.Auth;
using DnsServerCore.Tests.Auth;
using Xunit;

namespace DnsServerCore.Tests.Api;

/// <summary>
/// The console's one idle timeout, which replaces each user's session timeout for console sessions. Sessions read
/// the system clock, so these move a session's last-seen time back rather than wait.
/// </summary>
public sealed class IdleTimeoutTests : IClassFixture<RunningWebService>
{
    private readonly WebServiceHarness _web;

    public IdleTimeoutTests(RunningWebService running)
    {
        _web = running.Harness;
    }

    [Theory]
    [InlineData(60, false)]
    [InlineData(1790, false)]
    [InlineData(1810, true)]
    [InlineData(86400, true)]
    public async Task ASession_EndsOnceIdleLongerThanTheTimeout(int idleSeconds, bool expired)
    {
        string user = await _web.CreateUserAsync("idle-" + idleSeconds);
        string cookie = await _web.ConsoleSignInAsync(user);
        UserSession session = ConsoleSessionOf(user);
        SetLastSeen(session, DateTime.UtcNow.AddSeconds(-idleSeconds));

        V1Reply me = await _web.V1Async(HttpMethod.Get, "me", session: cookie);

        if (expired)
        {
            me.Expect(HttpStatusCode.Unauthorized, "unauthenticated");
            Assert.StartsWith(WebServiceHarness.ConsoleCookie + "=;", me.SessionSetCookie);
            Assert.DoesNotContain(session, _web.AuthManager.Sessions);
        }
        else
        {
            me.Expect(HttpStatusCode.OK);
            Assert.InRange(session.LastSeen, DateTime.UtcNow.AddSeconds(-5), DateTime.UtcNow);
        }
    }

    /// <summary>A user's own session timeout, which old-API sessions still use, doesn't apply to the console.</summary>
    [Theory]
    [InlineData(60, 120, false)]
    [InlineData(0, 1810, true)]
    [InlineData(604800, 1810, true)]
    public async Task TheUsersOwnTimeout_IsIgnored(int userTimeoutSeconds, int idleSeconds, bool expired)
    {
        string user = await _web.CreateUserAsync("idle-own-" + userTimeoutSeconds);
        (_web.AuthManager.GetUser(user) ?? throw new InvalidOperationException("No user.")).SessionTimeoutSeconds =
            userTimeoutSeconds;
        string cookie = await _web.ConsoleSignInAsync(user);
        SetLastSeen(ConsoleSessionOf(user), DateTime.UtcNow.AddSeconds(-idleSeconds));

        V1Reply me = await _web.V1Async(HttpMethod.Get, "me", session: cookie);

        me.Expect(expired ? HttpStatusCode.Unauthorized : HttpStatusCode.OK);
    }

    [Fact]
    public async Task AChangedTimeout_AppliesToSessionsAlreadyOpen_AndMeReportsIt()
    {
        string active = await _web.CreateUserAsync("idle-changed-active");
        string idle = await _web.CreateUserAsync("idle-changed-idle");
        string activeCookie = await _web.ConsoleSignInAsync(active);
        string idleCookie = await _web.ConsoleSignInAsync(idle);
        SetLastSeen(ConsoleSessionOf(idle), DateTime.UtcNow.AddSeconds(-150));

        try
        {
            _web.AuthManager.IdleTimeoutSeconds = 120;

            V1Reply me = await _web.V1Async(HttpMethod.Get, "me", session: activeCookie);
            V1Reply idleMe = await _web.V1Async(HttpMethod.Get, "me", session: idleCookie);

            Assert.Equal(120, me.Expect(HttpStatusCode.OK).Json.GetProperty("idleTimeoutSeconds").GetInt32());
            idleMe.Expect(HttpStatusCode.Unauthorized, "unauthenticated");
        }
        finally
        {
            _web.AuthManager.IdleTimeoutSeconds = AuthManager.DefaultIdleTimeoutSeconds;
        }
    }

    private UserSession ConsoleSessionOf(string username) =>
        _web.AuthManager.Sessions.Single(s => s.Type == UserSessionType.Console && s.User?.Username == username);

    private static void SetLastSeen(UserSession session, DateTime lastSeen) =>
        (typeof(UserSession).GetField("_lastSeen", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("UserSession no longer has a _lastSeen field."))
        .SetValue(session, lastSeen);
}
