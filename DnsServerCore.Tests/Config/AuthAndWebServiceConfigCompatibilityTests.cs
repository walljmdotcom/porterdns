using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using DnsServerCore.Auth;
using DnsServerCore.Tests.Fixtures;
using Xunit;

namespace DnsServerCore.Tests.Config;

public sealed class AuthAndWebServiceConfigCompatibilityTests
{
    /// <summary>
    /// auth.config is written from dictionaries keyed by string, so its entry order changes from
    /// run to run.
    /// </summary>
    [Fact]
    public async Task AuthConfig_SavesTheSameEntriesItLoaded()
    {
        using ConfigFolder folder = new();
        await using LogManager log = new(false, folder.Path);
        using AuthManager auth = new(folder.Path, log);

        using (FileStream fixture = Fixture.Open("auth.config"))
            auth.LoadConfig(fixture, out _);

        // Upstream has no devices section, so loading grants it to Administrators, and the save holds that grant
        // and a section count one higher besides every entry the fixture had.
        Permission? devices = auth.GetPermission(PermissionSection.Devices);
        Assert.NotNull(devices);
        Group? administrators = auth.GetGroup(Group.ADMINISTRATORS);
        Assert.NotNull(administrators);
        Assert.Equal(PermissionFlag.ViewModifyDelete, Assert.Single(devices.GroupPermissions).Value);
        Assert.Same(administrators, devices.GroupPermissions.Keys.Single());
        Assert.Empty(devices.UserPermissions);

        byte[] grant = [2, (byte)PermissionSection.Devices, 0, 1, 14, .. "Administrators"u8, 7, 0, 0, 0, 0];
        List<byte> expected = [.. Fixture.Bytes("auth.config"), .. grant];
        int sections = auth.Permissions.Count;
        Assert.True(expected.Remove((byte)(sections - 1)));
        expected.Add((byte)sections);
        ByteAssert.SameBytesInAnyOrder([.. expected], File.ReadAllBytes(folder.PathOf("auth.config")));

        Group? fixtureGroup = auth.GetGroup("Fixture Group");
        Assert.NotNull(fixtureGroup);
        Assert.Equal("fixture group", fixtureGroup.Description);

        User? user = auth.GetUser("fixtureuser");
        Assert.NotNull(user);
        Assert.Equal("Fixture User", user.DisplayName);
        Assert.Equal(600, user.SessionTimeoutSeconds);
        Assert.Equal(
            ["DNS Administrators", "Everyone", "Fixture Group"],
            user.MemberOfGroups.Select(static group => group.Name).Order()
        );

        Permission? zones = auth.GetPermission(PermissionSection.Zones);
        Assert.NotNull(zones);
        Assert.Equal(PermissionFlag.ViewModify, zones.UserPermissions[user]);
        Assert.Equal(PermissionFlag.View, zones.GroupPermissions[fixtureGroup]);

        UserSession token = Assert.Single(auth.Sessions);
        Assert.Equal(UserSessionType.ApiToken, token.Type);
        Assert.Equal("fixture-token", token.TokenName);
        Assert.Same(user, token.User);

        Assert.True(auth.SsoEnabled);
        Assert.Equal(new Uri("https://keycloak.fixture.test/realms/home"), auth.SsoAuthority);
        Assert.Equal("porter", auth.SsoClientId);
        Assert.True(auth.SsoAllowSignup);
        Assert.Equal("DNS Administrators", auth.SsoGroupMap["dns-admins"]);
    }

    [Fact]
    public async Task WebServiceConfig_SavesTheBytesItLoaded()
    {
        using ConfigFolder folder = new();
        await using DnsWebService webService = new(false, folder.Path);

        using (FileStream fixture = Fixture.Open("webservice.config"))
            webService.LoadConfig(fixture);

        Assert.Equal(Fixture.Bytes("webservice.config"), File.ReadAllBytes(folder.PathOf("webservice.config")));
    }
}
