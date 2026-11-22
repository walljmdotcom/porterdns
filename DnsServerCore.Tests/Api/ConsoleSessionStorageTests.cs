using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Threading.Tasks;
using DnsServerCore.Auth;
using DnsServerCore.Tests.Auth;
using TechnitiumLibrary.IO;
using TechnitiumLibrary.Net;
using Xunit;

namespace DnsServerCore.Tests.Api;

/// <summary>
/// How console sessions and the idle timeout are kept: in porter.db, with the session keyed by its hash, and in a
/// backup as auth.config's version 2 session records and signin.config.
/// </summary>
public sealed class ConsoleSessionStorageTests
{
    private static readonly string Key = new('c', 64);

    [Theory]
    [InlineData(60, 30, false)]
    [InlineData(60, 90, true)]
    [InlineData(1800, 1700, false)]
    [InlineData(1800, 1900, true)]
    public void AConsoleSession_ExpiresOnceIdleLongerThanTheTimeout(int timeoutSeconds, int idleSeconds, bool expired)
    {
        UserSession session = ReadConsoleSession(DateTime.UtcNow.AddSeconds(-idleSeconds), userTimeoutSeconds: 0);

        Assert.Equal(expired, session.HasExpired(timeoutSeconds));
    }

    [Theory]
    [InlineData(59, false)]
    [InlineData(60, true)]
    [InlineData(1800, true)]
    [InlineData(604800, true)]
    [InlineData(604801, false)]
    [InlineData(0, false)]
    public async Task TheIdleTimeout_IsBetweenAMinuteAndAWeek(int seconds, bool allowed)
    {
        using ConfigFolder folder = new();
        await using LogManager log = new(false, folder.Path);
        await using AuthManager auth = await AuthStore.OpenAsync(folder, log);

        if (allowed)
        {
            auth.IdleTimeoutSeconds = seconds;
            Assert.Equal(seconds, auth.IdleTimeoutSeconds);
        }
        else
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => auth.IdleTimeoutSeconds = seconds);
            Assert.Equal(AuthManager.DefaultIdleTimeoutSeconds, auth.IdleTimeoutSeconds);
        }
    }

    [Fact]
    public async Task TheIdleTimeout_SurvivesARestart_AndDefaultsToHalfAnHour()
    {
        using ConfigFolder folder = new();
        await using LogManager log = new(false, folder.Path);

        await using (AuthManager fresh = await AuthStore.OpenAsync(folder, log))
        {
            Assert.Equal(1800, fresh.IdleTimeoutSeconds);
            fresh.IdleTimeoutSeconds = 900;
            await fresh.SaveAsync();
        }

        await using AuthManager restarted = await AuthStore.OpenAsync(folder, log);
        Assert.Equal(900, restarted.IdleTimeoutSeconds);
    }

    [Fact]
    public async Task TheIdleTimeout_LoadsFromABackup()
    {
        using ConfigFolder folder = new();
        await using LogManager log = new(false, folder.Path);
        await using AuthManager auth = await AuthStore.OpenAsync(folder, log);
        using MemoryStream backup = new();
        using (BinaryWriter writer = new(backup, System.Text.Encoding.ASCII, leaveOpen: true))
        {
            writer.Write("SI"u8);
            writer.Write((byte)1);
            writer.Write(600);
        }

        backup.Position = 0;
        await auth.RestoreSignInAsync(backup);

        Assert.Equal(600, auth.IdleTimeoutSeconds);
        await using AuthManager restarted = await AuthStore.OpenAsync(folder, log);
        Assert.Equal(600, restarted.IdleTimeoutSeconds);
    }

    [Fact]
    public async Task ConsoleSessions_SurviveARestart_WithTheirMethodAndStartTime()
    {
        using ConfigFolder folder = new();
        await using LogManager log = new(false, folder.Path);
        UserSession created;

        await using (AuthManager auth = await AuthStore.OpenAsync(folder, log))
        {
            User user = auth.CreateUser("Stored", "stored", "stored-password");
            created = auth.CreateConsoleSession(Key, user, ConsoleSignInMethod.Keycloak, IPAddress.Loopback, "tests");
            await auth.SaveAsync();
        }

        await using AuthManager restarted = await AuthStore.OpenAsync(folder, log);
        UserSession? read = restarted.GetSession(Key);

        Assert.NotNull(read);
        Assert.Equal(UserSessionType.Console, read.Type);
        Assert.Equal(ConsoleSignInMethod.Keycloak, read.SignInMethod);
        Assert.Equal("stored", read.User.Username);
        Assert.Equal("tests", read.LastSeenUserAgent);
        Assert.InRange(read.CreatedAt, created.CreatedAt.AddSeconds(-1), created.CreatedAt.AddSeconds(1));
    }

    [Fact]
    public void AConsoleSessionKey_MustBeAHash()
    {
        User user = User.CreateLocalUser("Key", "key", "key-password");

        Assert.Throws<ArgumentException>(
            () => new UserSession("short", user, ConsoleSignInMethod.Local, IPAddress.Loopback, null)
        );
    }

    private static UserSession ReadConsoleSession(DateTime lastSeen, int userTimeoutSeconds)
    {
        User user = User.CreateLocalUser("Console", "console", "console-password");
        user.SessionTimeoutSeconds = userTimeoutSeconds;
        Dictionary<string, User> users = new() { [user.Username] = user };

        using MemoryStream stream = new();
        using BinaryWriter writer = new(stream);
        writer.Write((byte)2); // version
        stream.WriteShortString(Key);
        writer.Write((byte)UserSessionType.Console);
        writer.Write((byte)0); // no token name
        stream.WriteShortString(user.Username);
        stream.WriteDateTime(lastSeen);
        IPAddress.Loopback.WriteTo(writer);
        writer.Write((byte)0); // no user agent
        stream.WriteDateTime(lastSeen); // created
        writer.Write((byte)ConsoleSignInMethod.Local);

        stream.Position = 0;
        return new UserSession(new BinaryReader(stream), users);
    }
}
