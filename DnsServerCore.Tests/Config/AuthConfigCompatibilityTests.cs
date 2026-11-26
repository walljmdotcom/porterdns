using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using DnsServerCore.Auth;
using DnsServerCore.Tests.Auth;
using DnsServerCore.Tests.Fixtures;
using Xunit;

namespace DnsServerCore.Tests.Config;

public sealed class AuthConfigCompatibilityTests
{
    /// <summary>
    /// The fixture imported into porter.db and read back matches the fixture read straight from the file, entry for
    /// entry, and holds what the generator put in it.
    /// </summary>
    [Fact]
    public async Task AuthConfig_ImportsWithNothingLost()
    {
        using ConfigFolder folder = new();
        await using LogManager log = new(false, folder.Path);
        await File.WriteAllBytesAsync(
            folder.PathOf("auth.config"),
            Fixture.Bytes("auth.config"),
            TestContext.Current.CancellationToken
        );

        await (await AuthStore.OpenAsync(folder, log)).DisposeAsync();
        await using AuthManager auth = await AuthStore.OpenAsync(folder, log);

        using ConfigFolder otherFolder = new();
        await using LogManager otherLog = new(false, otherFolder.Path);
        await using AuthManager fromFile = await AuthStore.OpenAsync(otherFolder, otherLog);
        await using (FileStream fixture = Fixture.Open("auth.config"))
            await fromFile.RestoreAsync(fixture, null);

        Assert.Equal(AuthStore.Describe(fromFile), AuthStore.Describe(auth));

        // Upstream has no devices section, so the import grants it to Administrators.
        Permission? devices = auth.GetPermission(PermissionSection.Devices);
        Assert.NotNull(devices);
        Group? administrators = auth.GetGroup(Group.ADMINISTRATORS);
        Assert.NotNull(administrators);
        Assert.Equal(PermissionFlag.ViewModifyDelete, Assert.Single(devices.GroupPermissions).Value);
        Assert.Same(administrators, devices.GroupPermissions.Keys.Single());
        Assert.Empty(devices.UserPermissions);

        // The same goes for blocking, which stands in for upstream's Allowed and Blocked sections.
        Permission? blocking = auth.GetPermission(PermissionSection.Blocking);
        Assert.NotNull(blocking);
        Assert.Equal(PermissionFlag.ViewModifyDelete, Assert.Single(blocking.GroupPermissions).Value);
        Assert.Same(administrators, blocking.GroupPermissions.Keys.Single());

        Assert.Equal(
            ["Administrators", "DHCP Administrators", "DNS Administrators", "Everyone", "Fixture Group"],
            auth.Groups.Select(static group => group.Name).Order(StringComparer.Ordinal)
        );
        Group? fixtureGroup = auth.GetGroup("Fixture Group");
        Assert.NotNull(fixtureGroup);
        Assert.Equal("fixture group", fixtureGroup.Description);

        Assert.Equal(["admin", "fixtureuser"], auth.Users.Select(static user => user.Username).Order());
        User? user = auth.GetUser("fixtureuser");
        Assert.NotNull(user);
        Assert.Equal("Fixture User", user.DisplayName);
        Assert.Equal(600, user.SessionTimeoutSeconds);
        Assert.Equal(UserPasswordHashType.PBKDF2_SHA256, user.PasswordHashType);
        Assert.Equal(user.PasswordHash, user.GetPasswordHashFor("fixturepass"));
        Assert.Equal(
            ["DNS Administrators", "Everyone", "Fixture Group"],
            user.MemberOfGroups.Select(static group => group.Name).Order()
        );

        Permission? zones = auth.GetPermission(PermissionSection.Zones);
        Assert.NotNull(zones);
        Assert.Equal(PermissionFlag.ViewModify, zones.UserPermissions[user]);
        Assert.Equal(PermissionFlag.View, zones.GroupPermissions[fixtureGroup]);
        Assert.Equal(PermissionFlag.ViewModifyDelete, zones.GroupPermissions[administrators]);

        Permission? zone = auth.GetPermission(PermissionSection.Zones, "fixture.test");
        Assert.NotNull(zone);
        Assert.Equal(PermissionFlag.ViewModifyDelete, zone.GroupPermissions[administrators]);
        Assert.Contains(zones.SubItemPermissions.Keys, static name => name == "signed.fixture.test");

        UserSession token = Assert.Single(auth.Sessions);
        Assert.Equal(UserSessionType.ApiToken, token.Type);
        Assert.Equal("fixture-token", token.TokenName);
        Assert.Same(user, token.User);
        Assert.Same(token, auth.GetSession(token.Token));

        Assert.True(auth.SsoEnabled);
        Assert.Equal(new Uri("https://keycloak.fixture.test/realms/home"), auth.SsoAuthority);
        Assert.Equal("porter", auth.SsoClientId);
        Assert.Equal("fixture-secret", auth.SsoClientSecret);
        Assert.True(auth.SsoAllowSignup);
        Assert.True(auth.SsoAllowSignupOnlyForMappedUsers);
        Assert.NotNull(auth.SsoGroupMap);
        Assert.Equal("DNS Administrators", auth.SsoGroupMap["dns-admins"]);
        Assert.Equal("Administrators", auth.SsoGroupMap["admins"]);
        Assert.Equal(AuthManager.DefaultIdleTimeoutSeconds, auth.IdleTimeoutSeconds);
    }

    /// <summary>An earlier PorterDNS build kept the idle timeout in signin.config beside auth.config.</summary>
    [Fact]
    public async Task SignInConfig_ImportsWithAuthConfig()
    {
        using ConfigFolder folder = new();
        await using LogManager log = new(false, folder.Path);
        await File.WriteAllBytesAsync(
            folder.PathOf("auth.config"),
            Fixture.Bytes("auth.config"),
            TestContext.Current.CancellationToken
        );
        await File.WriteAllBytesAsync(
            folder.PathOf("signin.config"),
            [.. "SI"u8, 1, .. BitConverter.GetBytes(900)],
            TestContext.Current.CancellationToken
        );

        await (await AuthStore.OpenAsync(folder, log)).DisposeAsync();
        await using AuthManager auth = await AuthStore.OpenAsync(folder, log);

        Assert.Equal(900, auth.IdleTimeoutSeconds);
        Assert.NotNull(auth.GetUser("fixtureuser"));
    }

    /// <summary>
    /// After the import, the files stay where they are, unchanged, and a change porter.db holds isn't undone by
    /// reading them again.
    /// </summary>
    [Fact]
    public async Task TheImport_RunsOnce()
    {
        using ConfigFolder folder = new();
        await using LogManager log = new(false, folder.Path);
        byte[] fixture = Fixture.Bytes("auth.config");
        byte[] signIn = [.. "SI"u8, 1, .. BitConverter.GetBytes(900)];
        await File.WriteAllBytesAsync(folder.PathOf("auth.config"), fixture, TestContext.Current.CancellationToken);
        await File.WriteAllBytesAsync(folder.PathOf("signin.config"), signIn, TestContext.Current.CancellationToken);

        await using (AuthManager imported = await AuthStore.OpenAsync(folder, log))
        {
            Assert.True(imported.DeleteUser("fixtureuser"));
            imported.IdleTimeoutSeconds = 120;
            await imported.SaveAsync();
        }

        await using AuthManager restarted = await AuthStore.OpenAsync(folder, log);

        Assert.Null(restarted.GetUser("fixtureuser"));
        Assert.Empty(restarted.Sessions);
        Assert.Equal(120, restarted.IdleTimeoutSeconds);
        Assert.Equal(
            fixture,
            await File.ReadAllBytesAsync(folder.PathOf("auth.config"), TestContext.Current.CancellationToken)
        );
        Assert.Equal(
            signIn,
            await File.ReadAllBytesAsync(folder.PathOf("signin.config"), TestContext.Current.CancellationToken)
        );
    }

    /// <summary>An auth.config that can't be read fails the start, rather than starting with a default admin.</summary>
    [Theory]
    [InlineData(new byte[] { (byte)'A', (byte)'S', 9 })]
    [InlineData(new byte[] { (byte)'X', (byte)'X', 4 })]
    [InlineData(new byte[] { (byte)'A', (byte)'S', 4, 1 })]
    [InlineData(new byte[] { (byte)'A' })]
    public async Task ADamagedAuthConfig_ImportsNothing(byte[] content)
    {
        using ConfigFolder folder = new();
        await using LogManager log = new(false, folder.Path);
        await File.WriteAllBytesAsync(folder.PathOf("auth.config"), content, TestContext.Current.CancellationToken);

        InvalidDataException refused = await Assert.ThrowsAsync<InvalidDataException>(
            () => AuthStore.OpenAsync(folder, log)
        );

        Assert.Contains("auth.config", refused.Message, StringComparison.Ordinal);
        Assert.Empty(await AuthStore.RowsAsync(folder.Path, "SELECT id FROM auth_settings"));
        Assert.Empty(await AuthStore.RowsAsync(folder.Path, "SELECT username FROM auth_users"));
    }
}
