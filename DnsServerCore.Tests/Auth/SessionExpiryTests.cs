using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using DnsServerCore.Auth;
using TechnitiumLibrary.IO;
using TechnitiumLibrary.Net;
using Xunit;

namespace DnsServerCore.Tests.Auth;

/// <summary>
/// When a session counts as expired. Sessions read the system clock and the shortest timeout is a
/// minute, so these build sessions last seen in the past from the auth config's session format
/// instead of waiting. The web service deletes a session it finds expired and answers invalid-token.
/// </summary>
public sealed class SessionExpiryTests
{
    // Only console sessions read it; these sessions use their user's timeout or none.
    private const int ConsoleIdleTimeoutSeconds = 60;

    [Theory]
    [InlineData(60, 30, false)]
    [InlineData(60, 90, true)]
    [InlineData(1800, 1700, false)]
    [InlineData(1800, 1900, true)]
    public void Standard_ExpiresOnceIdleLongerThanTheUsersTimeout(int timeoutSeconds, int idleSeconds, bool expired)
    {
        UserSession session = LastSeen(UserSessionType.Standard, TimeSpan.FromSeconds(idleSeconds), timeoutSeconds);

        Assert.Equal(expired, session.HasExpired(ConsoleIdleTimeoutSeconds));
    }

    [Fact]
    public void Standard_WithAZeroTimeout_NeverExpires()
    {
        UserSession session = LastSeen(UserSessionType.Standard, TimeSpan.FromDays(3650), timeoutSeconds: 0);

        Assert.False(session.HasExpired(ConsoleIdleTimeoutSeconds));
    }

    [Fact]
    public void Standard_SeenAgain_IsNoLongerExpired()
    {
        UserSession session = LastSeen(UserSessionType.Standard, TimeSpan.FromSeconds(90), timeoutSeconds: 60);
        Assert.True(session.HasExpired(ConsoleIdleTimeoutSeconds));

        session.UpdateLastSeen(IPAddress.Loopback, "porter-tests");

        Assert.False(session.HasExpired(ConsoleIdleTimeoutSeconds));
    }

    [Fact]
    public void ApiToken_NeverExpires()
    {
        UserSession session = LastSeen(UserSessionType.ApiToken, TimeSpan.FromDays(3650), timeoutSeconds: 60);

        Assert.False(session.HasExpired(ConsoleIdleTimeoutSeconds));
    }

    /// <summary>The web service deletes a single-use token on first use, before it checks expiry.</summary>
    [Fact]
    public void SingleUse_AlwaysCountsAsExpired()
    {
        UserSession session = LastSeen(UserSessionType.SingleUse, TimeSpan.Zero, timeoutSeconds: 60);

        Assert.True(session.HasExpired(ConsoleIdleTimeoutSeconds));
    }

    [Fact]
    public void Session_OfAUserNoLongerInTheConfig_HasExpired()
    {
        UserSession session = Read(UserSessionType.ApiToken, "deleted-user", DateTime.UtcNow, []);

        Assert.Null(session.User);
        Assert.True(session.HasExpired(ConsoleIdleTimeoutSeconds));
    }

    private static UserSession LastSeen(UserSessionType type, TimeSpan idle, int timeoutSeconds)
    {
        User user = User.CreateLocalUser("Expiry", "expiry", "expiry-password");
        user.SessionTimeoutSeconds = timeoutSeconds;

        Dictionary<string, User> users = new() { [user.Username] = user };
        return Read(type, user.Username, DateTime.UtcNow - idle, users);
    }

    private static UserSession Read(
        UserSessionType type,
        string username,
        DateTime lastSeen,
        Dictionary<string, User> users
    )
    {
        using MemoryStream stream = new();
        using BinaryWriter writer = new(stream);
        writer.Write((byte)1); // version
        stream.WriteShortString(new string('a', 64)); // token
        writer.Write((byte)type);
        writer.Write((byte)0); // no token name
        stream.WriteShortString(username);
        stream.WriteDateTime(lastSeen);
        IPAddress.Loopback.WriteTo(writer);
        writer.Write((byte)0); // no user agent

        stream.Position = 0;
        return new UserSession(new BinaryReader(stream), users);
    }
}
