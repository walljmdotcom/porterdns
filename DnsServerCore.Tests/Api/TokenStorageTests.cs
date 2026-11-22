using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Reflection;
using System.Threading.Tasks;
using DnsServerCore.Auth;
using DnsServerCore.Tests.Auth;
using Xunit;

namespace DnsServerCore.Tests.Api;

/// <summary>How /api/v1 tokens are kept: in porter.db, keyed by their secret's hash, with their permissions.</summary>
public sealed class TokenStorageTests
{
    private static readonly string Key = new('d', 64);

    private static readonly Dictionary<PermissionSection, PermissionFlag> NoPermissions = [];

    [Fact]
    public async Task ATokenSurvivesARestart_WithItsOwnPermissionsAndExpiry()
    {
        using ConfigFolder folder = new();
        await using LogManager log = new(false, folder.Path);
        DateTime expiresAt = new(2031, 2, 3, 4, 5, 6, 789, DateTimeKind.Utc);

        await using (AuthManager auth = await AuthStore.OpenAsync(folder, log))
        {
            User admin = auth.GetUser("admin") ?? throw new InvalidOperationException("No admin.");
            Dictionary<PermissionSection, PermissionFlag> permissions = new()
            {
                [PermissionSection.Dashboard] = PermissionFlag.View,
                [PermissionSection.Zones] = PermissionFlag.ViewModify,
            };

            UserSession token = auth.CreateScopedToken(Key, "grafana", admin, permissions, expiresAt);
            token.UpdateLastSeen(IPAddress.Parse("192.0.2.9"), "prometheus");
            await auth.SaveAsync();
        }

        await using AuthManager restarted = await AuthStore.OpenAsync(folder, log);
        UserSession read = restarted.GetSession(Key) ?? throw new InvalidOperationException("The token wasn't read.");

        Assert.Equal(UserSessionType.ScopedToken, read.Type);
        Assert.Equal("grafana", read.TokenName);
        Assert.Equal("admin", read.User.Username);
        Assert.Equal(expiresAt, read.ExpiresAt);
        Assert.Equal(2, read.TokenPermissions.Count);
        Assert.True(read.TokenAllows(PermissionSection.Zones, PermissionFlag.Modify));
        Assert.False(read.TokenAllows(PermissionSection.Zones, PermissionFlag.Delete));
        Assert.False(read.TokenAllows(PermissionSection.Settings, PermissionFlag.View));
        Assert.True(read.HasBeenUsed);
        Assert.Equal(IPAddress.Parse("192.0.2.9"), read.LastSeenRemoteAddress);
    }

    [Fact]
    public async Task AnExpiredToken_IsDroppedAtLoad()
    {
        using ConfigFolder folder = new();
        await using LogManager log = new(false, folder.Path);

        await using (AuthManager auth = await AuthStore.OpenAsync(folder, log))
        {
            User admin = auth.GetUser("admin") ?? throw new InvalidOperationException("No admin.");
            DateTime inAMinute = DateTime.UtcNow.AddMinutes(1);
            UserSession token = auth.CreateScopedToken(Key, "short", admin, NoPermissions, inAMinute);
            Assert.False(token.HasExpired(AuthManager.DefaultIdleTimeoutSeconds));

            // A token can't be made already expired, so its expiry is moved back instead of waiting.
            const BindingFlags Private = BindingFlags.NonPublic | BindingFlags.Instance;
            FieldInfo expiry = typeof(UserSession).GetField("_expiresAt", Private)
                ?? throw new InvalidOperationException("UserSession no longer has an _expiresAt field.");
            expiry.SetValue(token, (DateTime?)DateTime.UtcNow.AddMinutes(-1));
            Assert.True(token.HasExpired(AuthManager.DefaultIdleTimeoutSeconds));
            await auth.SaveAsync();
        }

        await using AuthManager restarted = await AuthStore.OpenAsync(folder, log);
        Assert.Null(restarted.GetSession(Key));
    }

    [Fact]
    public async Task ATokenWiderThanItsMaker_CantBeMade()
    {
        using ConfigFolder folder = new();
        await using LogManager log = new(false, folder.Path);
        await using AuthManager auth = await AuthStore.OpenAsync(folder, log);
        User user = auth.CreateUser("Plain", "plain", "plain-password");

        Assert.Throws<InvalidOperationException>(
            () => auth.CreateScopedToken(
                Key,
                "wide",
                user,
                new Dictionary<PermissionSection, PermissionFlag>
                {
                    [PermissionSection.Settings] = PermissionFlag.View,
                },
                null
            )
        );
        Assert.Null(auth.GetSession(Key));
    }
}
