using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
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

            // The API refuses an expiry in the past, so the auth manager moves it back instead of waiting.
            auth.EditScopedToken(token, admin, "short", NoPermissions, DateTime.UtcNow.AddMinutes(-1));
            Assert.True(token.HasExpired(AuthManager.DefaultIdleTimeoutSeconds));
            await auth.SaveAsync();
        }

        await using AuthManager restarted = await AuthStore.OpenAsync(folder, log);
        Assert.Null(restarted.GetSession(Key));
    }

    [Fact]
    public async Task AnEditedToken_SurvivesARestart_WithItsNewTermsAndItsKey()
    {
        using ConfigFolder folder = new();
        await using LogManager log = new(false, folder.Path);

        await using (AuthManager auth = await AuthStore.OpenAsync(folder, log))
        {
            User admin = auth.GetUser("admin") ?? throw new InvalidOperationException("No admin.");
            UserSession token = auth.CreateScopedToken(
                Key,
                "before",
                admin,
                new Dictionary<PermissionSection, PermissionFlag>
                {
                    [PermissionSection.Dashboard] = PermissionFlag.View,
                },
                new DateTime(2031, 2, 3, 4, 5, 6, 789, DateTimeKind.Utc)
            );

            auth.EditScopedToken(
                token,
                admin,
                "after",
                new Dictionary<PermissionSection, PermissionFlag>
                {
                    [PermissionSection.Logs] = PermissionFlag.ViewModify,
                },
                null
            );
            await auth.SaveAsync();
        }

        await using AuthManager restarted = await AuthStore.OpenAsync(folder, log);
        UserSession read = restarted.GetSession(Key) ?? throw new InvalidOperationException("The token wasn't read.");

        Assert.Equal("after", read.TokenName);
        Assert.Null(read.ExpiresAt);
        Assert.Equal(PermissionFlag.ViewModify, Assert.Single(read.TokenPermissions).Value);
        Assert.False(read.TokenAllows(PermissionSection.Dashboard, PermissionFlag.View));
        Assert.True(read.TokenAllows(PermissionSection.Logs, PermissionFlag.Modify));
    }

    /// <summary>
    /// The editor holds nothing on settings. Each row is the flags the token holds there before the edit, and the
    /// flags the edit asks for.
    /// </summary>
    [Theory]
    [InlineData("None", "View", false)]
    [InlineData("View", "ViewModify", false)]
    [InlineData("View", "View", true)]
    [InlineData("ViewModify", "View", true)]
    [InlineData("ViewModify", "None", true)]
    public async Task AnEdit_MayKeepAFlagItsEditorLacks_ButNotAddOne(string heldFlags, string wantedFlags, bool allowed)
    {
        PermissionFlag held = Enum.Parse<PermissionFlag>(heldFlags);
        PermissionFlag wanted = Enum.Parse<PermissionFlag>(wantedFlags);
        using ConfigFolder folder = new();
        await using LogManager log = new(false, folder.Path);
        await using AuthManager auth = await AuthStore.OpenAsync(folder, log);
        User admin = auth.GetUser("admin") ?? throw new InvalidOperationException("No admin.");
        User editor = auth.CreateUser("Plain", "plain", "plain-password");
        UserSession token = auth.CreateScopedToken(
            Key,
            "t",
            admin,
            new Dictionary<PermissionSection, PermissionFlag> { [PermissionSection.Settings] = held },
            null
        );
        Dictionary<PermissionSection, PermissionFlag> permissions = new() { [PermissionSection.Settings] = wanted };

        if (allowed)
        {
            auth.EditScopedToken(token, editor, "t", permissions, null);
            Assert.Equal(wanted, token.TokenPermissions[PermissionSection.Settings]);
        }
        else
        {
            Assert.Throws<InvalidOperationException>(() => auth.EditScopedToken(token, editor, "t", permissions, null));
            Assert.Equal(held, token.TokenPermissions[PermissionSection.Settings]);
        }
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
