using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using DnsServerCore.Api;
using DnsServerCore.Auth;
using DnsServerCore.Tests.EndToEnd;
using TechnitiumLibrary.Security.OTP;
using Xunit;

namespace DnsServerCore.Tests.Auth;

/// <summary>
/// Users, groups, grants, sessions, tokens, and sign-in settings in porter.db: what a restart keeps, when a change
/// reaches the disk, and what the server refuses to start on.
/// </summary>
public sealed class AuthStorageTests : IClassFixture<RunningWebService>
{
    private static readonly string ConsoleKey = new('c', 64);
    private static readonly string TokenKey = new('d', 64);

    private readonly WebServiceHarness _web;

    public AuthStorageTests(RunningWebService running)
    {
        _web = running.Harness;
    }

    [Fact]
    public async Task EveryAuthField_SurvivesARestart()
    {
        using ConfigFolder folder = new();
        await using LogManager log = new(false, folder.Path);
        List<string> before;

        await using (AuthManager auth = await AuthStore.OpenAsync(folder, log))
        {
            User admin = auth.GetUser("admin") ?? throw new InvalidOperationException("No admin.");
            Group nightOps = auth.CreateGroup("Night Ops", "after hours");

            User rich = auth.CreateUser("Rich Person", "rich", "rich-password");
            rich.SessionTimeoutSeconds = 600;
            rich.ReplaceTOTP(AuthenticatorKeyUri.Generate("porter", "rich"));
            rich.LoggedInFrom(IPAddress.Parse("2001:db8::7"));
            rich.LoggedInFrom(IPAddress.Parse("192.0.2.7"));
            rich.AddToGroup(nightOps);

            User keycloak = auth.CreateSsoUser("Keycloak Person", "kc", "subject-123");
            keycloak.Disabled = true;

            auth.SetPermission(PermissionSection.Devices, rich, PermissionFlag.View);
            auth.SetPermission(PermissionSection.Logs, nightOps, PermissionFlag.ViewModify);
            auth.SetPermission(PermissionSection.Zones, "rich.test", rich, PermissionFlag.ViewModify);
            auth.SetPermission(PermissionSection.Zones, "rich.test", nightOps, PermissionFlag.View);
            auth.SetPermission(PermissionSection.Zones, "", nightOps, PermissionFlag.View);
            auth.SetPermission(PermissionSection.Zones, "emptied.test", rich, PermissionFlag.View);
            Assert.True(auth.RemovePermission(PermissionSection.Zones, "emptied.test", rich));

            auth.CreateSession(UserSessionType.Standard, null, rich, IPAddress.Loopback, "old console");
            auth.CreateSession(UserSessionType.ApiToken, "old token", rich, IPAddress.Loopback, null);
            auth.CreateConsoleSession(ConsoleKey, rich, ConsoleSignInMethod.Keycloak, IPAddress.Loopback, "browser");
            UserSession token = auth.CreateScopedToken(
                TokenKey,
                "grafana",
                admin,
                new Dictionary<PermissionSection, PermissionFlag>
                {
                    [PermissionSection.Dashboard] = PermissionFlag.View,
                    [PermissionSection.Zones] = PermissionFlag.ViewModify,
                },
                DateTime.UtcNow.AddDays(30)
            );
            token.UpdateLastSeen(IPAddress.Parse("192.0.2.9"), "prometheus");

            auth.IdleTimeoutSeconds = 900;
            auth.SsoEnabled = true;
            auth.SsoAuthority = new Uri("https://keycloak.test/realms/home");
            auth.SsoClientId = "porter";
            auth.SsoClientSecret = "client-secret";
            auth.SsoMetadataAddress = new Uri("https://keycloak.test/realms/home/.well-known/openid-configuration");
            auth.SsoScopes = new HashSet<string> { "openid", "profile", "groups" };
            auth.SsoAllowSignup = true;
            auth.SsoAllowSignupOnlyForMappedUsers = false;
            auth.SsoGroupMap = new Dictionary<string, string> { ["ops"] = "Night Ops" };

            await auth.SaveAsync();
            before = AuthStore.Describe(auth);
        }

        await using AuthManager restarted = await AuthStore.OpenAsync(folder, log);

        Assert.Equal(before, AuthStore.Describe(restarted));
        Assert.Contains(before, static line => line == "section Zones item ''");
        Assert.Contains(before, static line => line == "section Zones item 'emptied.test'");
        Assert.Equal(4, restarted.Sessions.Count);

        User? read = restarted.GetUser("rich");
        Assert.NotNull(read);
        Assert.Equal(read.PasswordHash, read.GetPasswordHashFor("rich-password"));
        Assert.True(read.TOTPEnabled);
        Assert.True(restarted.IsPermitted(PermissionSection.Zones, "rich.test", read, PermissionFlag.Modify));
        Assert.False(restarted.IsPermitted(PermissionSection.Zones, "rich.test", read, PermissionFlag.Delete));
    }

    [Fact]
    public async Task EveryAuthChangeMadeThroughTheApi_SurvivesARestart()
    {
        await using WebServiceHarness web = await WebServiceHarness.StartAsync();
        string admin = await web.AdminSessionAsync();

        (await web.V1Async(HttpMethod.Post, "groups", new { name = "Night Ops", description = "after hours" }, admin))
            .Expect(HttpStatusCode.Created);
        (await web.V1Async(
            HttpMethod.Post,
            "users",
            new
            {
                username = "rs-kept",
                displayName = "Kept",
                password = "kept-password",
                groups = new[] { "Night Ops" },
            },
            admin
        )).Expect(HttpStatusCode.Created);
        string off = await web.CreateUserAsync("rs-off");
        (await web.V1Async(HttpMethod.Patch, "users/" + off, new { disabled = true }, admin)).Expect(HttpStatusCode.OK);

        object deviceGrants = new
        {
            users = new[] { new { username = "rs-kept", view = true, modify = false, delete = false } },
            groups = new[] { new { name = "Night Ops", view = true, modify = true, delete = false } },
        };
        (await web.V1Async(HttpMethod.Put, "permissions/devices", deviceGrants, admin)).Expect(HttpStatusCode.OK);

        (await web.V1Async(HttpMethod.Post, "zones", new { name = "restart.test", type = "primary" }, admin))
            .Expect(HttpStatusCode.Created);
        object zoneGrants = new
        {
            users = new[] { new { username = "rs-kept", view = true, modify = true, delete = false } },
            groups = Array.Empty<object>(),
        };
        (await web.V1Async(HttpMethod.Put, "zones/restart.test/permissions", zoneGrants, admin))
            .Expect(HttpStatusCode.OK);

        (await web.V1Async(HttpMethod.Put, "settings/sign-in", SignInSettings(900), admin)).Expect(HttpStatusCode.OK);

        string session = await web.ConsoleSignInAsync("rs-kept", "kept-password");
        (_, string secret) = await web.CreateApiTokenAsync(session, new { devices = WebServiceHarness.Flags(true) });

        await web.WebService.StopAsync();
        await web.WebService.StartAsync(throwIfBindFails: true);

        (await web.V1Async(HttpMethod.Get, "me", session: session)).Expect(HttpStatusCode.OK);
        (await web.V1WithTokenAsync(HttpMethod.Get, "devices", secret)).Expect(HttpStatusCode.OK);
        await web.ConsoleSignInAsync("rs-kept", "kept-password");
        (await web.V1Async(
            HttpMethod.Post,
            "auth/local",
            new { username = off, password = WebServiceHarness.UserPassword, totp = (string?)null }
        )).Expect(HttpStatusCode.Forbidden);

        AuthManager auth = web.AuthManager;
        User kept = auth.GetUser("rs-kept") ?? throw new InvalidOperationException("rs-kept is gone.");
        Group nightOps = auth.GetGroup("Night Ops") ?? throw new InvalidOperationException("Night Ops is gone.");
        Assert.Equal("Kept", kept.DisplayName);
        Assert.Equal("after hours", nightOps.Description);
        Assert.True(kept.IsMemberOfGroup(nightOps));
        Assert.True(auth.GetUser(off)?.Disabled);
        Permission devices = auth.GetPermission(PermissionSection.Devices)
            ?? throw new InvalidOperationException("The devices grants are gone.");
        Assert.Equal(PermissionFlag.View, devices.UserPermissions[kept]);
        Assert.Equal(PermissionFlag.ViewModify, devices.GroupPermissions[nightOps]);
        Assert.True(auth.IsPermitted(PermissionSection.Zones, "restart.test", kept, PermissionFlag.Modify));
        Assert.False(auth.IsPermitted(PermissionSection.Zones, "restart.test", kept, PermissionFlag.Delete));
        Assert.Equal(900, auth.IdleTimeoutSeconds);
    }

    /// <summary>
    /// Each call that grants or takes away access has written porter.db by the time it returns. A save left to the
    /// timer would fail these checks, since it waits five seconds.
    /// </summary>
    [Fact]
    public async Task AnAccessChange_IsInPorterDbWhenItsCallReturns()
    {
        string folder = _web.WebService.ConfigFolder;
        string admin = await _web.AdminSessionAsync();
        string user = await _web.CreateUserAsync("disk-user");
        Assert.Single(await AuthStore.RowsAsync(folder, "SELECT 1 FROM auth_users WHERE username = 'disk-user'"));

        (await _web.V1Async(HttpMethod.Post, "groups", new { name = "Disk Group" }, admin))
            .Expect(HttpStatusCode.Created);
        (await _web.V1Async(HttpMethod.Patch, "groups/Disk Group", new { members = new[] { user } }, admin))
            .Expect(HttpStatusCode.OK);
        Assert.Single(await AuthStore.RowsAsync(
            folder,
            "SELECT 1 FROM auth_group_members WHERE username = 'disk-user' AND group_name = 'Disk Group'"
        ));

        object grants = new
        {
            users = new[] { new { username = user, view = true, modify = false, delete = false } },
            groups = Array.Empty<object>(),
        };
        (await _web.V1Async(HttpMethod.Put, "permissions/logs", grants, admin)).Expect(HttpStatusCode.OK);
        Assert.Equal(
            (long)PermissionFlag.View,
            Assert.Single(await AuthStore.RowsAsync(
                folder,
                "SELECT flags FROM auth_section_user_grants WHERE username = 'disk-user' AND section = 11"
            ))[0]
        );

        (await _web.V1Async(HttpMethod.Post, "zones", new { name = "disk.test", type = "primary" }, admin))
            .Expect(HttpStatusCode.Created);
        (await _web.V1Async(HttpMethod.Put, "zones/disk.test/permissions", grants, admin)).Expect(HttpStatusCode.OK);
        Assert.Single(await AuthStore.RowsAsync(
            folder,
            "SELECT 1 FROM auth_item_user_grants WHERE username = 'disk-user' AND item = 'disk.test'"
        ));

        string session = await _web.ConsoleSignInAsync(user);
        (string id, string secret) =
            await _web.CreateApiTokenAsync(session, new { logs = WebServiceHarness.Flags(true) });
        string tokenKey = Convert.ToHexStringLower(SHA256.HashData(Encoding.ASCII.GetBytes(secret)));
        (await _web.V1Async(HttpMethod.Delete, "tokens/" + id, session: session)).Expect(HttpStatusCode.NoContent);
        Assert.Empty(await AuthStore.RowsAsync(folder, "SELECT 1 FROM auth_sessions WHERE token = '" + tokenKey + "'"));

        UserSession console = _web.AuthManager.Sessions.Single(
            s => (s.Type == UserSessionType.Console) && (s.User.Username == user)
        );
        string sessionKey = console.Token;
        (await _web.V1Async(HttpMethod.Delete, "sessions/" + ApiKeys.IdOf(console), session: admin))
            .Expect(HttpStatusCode.NoContent);
        Assert.Empty(
            await AuthStore.RowsAsync(folder, "SELECT 1 FROM auth_sessions WHERE token = '" + sessionKey + "'")
        );

        object passwordBefore = Assert.Single(
            await AuthStore.RowsAsync(folder, "SELECT password_hash FROM auth_users WHERE username = 'disk-user'")
        )[0] ?? "";
        (await _web.V1Async(HttpMethod.Patch, "users/" + user, new { password = "new-disk-password" }, admin))
            .Expect(HttpStatusCode.OK);
        Assert.NotEqual(
            passwordBefore,
            Assert.Single(
                await AuthStore.RowsAsync(folder, "SELECT password_hash FROM auth_users WHERE username = 'disk-user'")
            )[0]
        );

        (await _web.V1Async(HttpMethod.Patch, "users/" + user, new { disabled = true }, admin))
            .Expect(HttpStatusCode.OK);
        Assert.Equal(
            1L,
            Assert.Single(
                await AuthStore.RowsAsync(folder, "SELECT disabled FROM auth_users WHERE username = 'disk-user'")
            )[0]
        );

        (await _web.V1Async(HttpMethod.Delete, "users/" + user, session: admin)).Expect(HttpStatusCode.NoContent);
        Assert.Empty(await AuthStore.RowsAsync(folder, "SELECT 1 FROM auth_users WHERE username = 'disk-user'"));
    }

    /// <summary>
    /// porter.db holding only part of the auth data stops the start, rather than the server making a default admin or
    /// starting with no one able to sign in.
    /// </summary>
    [Theory]
    [InlineData("DELETE FROM auth_settings", "no sign-in settings")]
    [InlineData("DELETE FROM auth_users", "no users")]
    [InlineData("DELETE FROM auth_groups WHERE name = 'Administrators'", "no Administrators group")]
    [InlineData("UPDATE auth_settings SET idle_timeout_seconds = 5", "idle timeout")]
    public async Task DamagedAuthData_IsRefused(string damage, string named)
    {
        using ConfigFolder folder = new();
        await using LogManager log = new(false, folder.Path);
        await (await AuthStore.OpenAsync(folder, log)).DisposeAsync();
        await AuthStore.ExecuteAsync(folder.Path, damage);
        List<object?[]> users = await AuthStore.RowsAsync(folder.Path, "SELECT username FROM auth_users");

        InvalidDataException refused = await Assert.ThrowsAsync<InvalidDataException>(
            () => AuthStore.OpenAsync(folder, log)
        );

        Assert.Contains("porter.db's auth data is damaged", refused.Message, StringComparison.Ordinal);
        Assert.Contains(named, refused.Message, StringComparison.Ordinal);
        Assert.Equal(
            users.Select(static row => row[0]),
            (await AuthStore.RowsAsync(folder.Path, "SELECT username FROM auth_users")).Select(static row => row[0])
        );
    }

    [Fact]
    public async Task DamagedAuthData_FailsTheStart()
    {
        using ConfigFolder folder = new();
        await WebServiceHarness.WriteConfigAsync(folder, LoopbackPorts.Free(), LoopbackPorts.Free(), null);
        await AuthStore.ExecuteAsync(folder.Path, "DELETE FROM auth_settings");
        await using DnsWebService webService = new(false, folder.Path);

        await Assert.ThrowsAsync<InvalidDataException>(() => webService.StartAsync(throwIfBindFails: true));

        Assert.Empty(await AuthStore.RowsAsync(folder.Path, "SELECT id FROM auth_settings"));
    }

    /// <summary>
    /// A resetadmin.config in the config folder gives admin the password "admin" with two-factor sign-in off, once.
    /// </summary>
    [Fact]
    public async Task AResetAdminFile_ResetsTheAdminOnce()
    {
        using ConfigFolder folder = new();
        await using LogManager log = new(false, folder.Path);

        await using (AuthManager auth = await AuthStore.OpenAsync(folder, log))
        {
            User admin = auth.GetUser("admin") ?? throw new InvalidOperationException("No admin.");
            admin.ChangePassword("changed-password");
            admin.ReplaceTOTP(AuthenticatorKeyUri.Generate("porter", "admin"));
            admin.Disabled = true;
            await auth.SaveAsync();
        }

        await File.WriteAllTextAsync(folder.PathOf("resetadmin.config"), "", TestContext.Current.CancellationToken);

        await (await AuthStore.OpenAsync(folder, log)).DisposeAsync();
        await using AuthManager restarted = await AuthStore.OpenAsync(folder, log);

        User reset = restarted.GetUser("admin") ?? throw new InvalidOperationException("No admin.");
        Assert.Equal(reset.PasswordHash, reset.GetPasswordHashFor("admin"));
        Assert.False(reset.TOTPEnabled);
        Assert.False(reset.Disabled);
        Assert.False(File.Exists(folder.PathOf("resetadmin.config")));
    }

    private static object SignInSettings(int idleTimeoutSeconds) =>
        new
        {
            oidc = new
            {
                enabled = false,
                authority = (string?)null,
                clientId = (string?)null,
                scopes = new[] { "openid", "profile", "email" },
                metadataAddress = (string?)null,
                allowSignUp = false,
                signUpOnlyMappedGroups = true,
                groupMap = new[] { new { keycloakGroup = "ops", group = "Night Ops" } },
            },
            idleTimeoutSeconds,
        };
}
