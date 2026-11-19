using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Xunit;

namespace DnsServerCore.Tests.Auth;

/// <summary>
/// The group and permission admin endpoints of the old HTTP API, and the zone permissions endpoint. The new API's
/// permissions have to keep what these grant and refuse.
/// </summary>
public sealed class GroupAndPermissionAdminTests : IClassFixture<RunningWebService>
{
    private const string Denied = "Access was denied.";

    private readonly WebServiceHarness _web;

    public GroupAndPermissionAdminTests(RunningWebService running)
    {
        _web = running.Harness;
    }

    [Fact]
    public async Task Group_CreateListGetSetMembersRenameAndDelete()
    {
        string admin = await _web.AdminTokenAsync();
        string user = await _web.CreateUserAsync("grp-member");

        JsonElement created = (await _web.CallAsync(
            "/api/admin/groups/create",
            admin,
            ("group", "Ops"),
            ("description", "night shift")
        )).EnsureOk().Response;
        Assert.Equal("Ops", created.GetProperty("name").GetString());

        string[] listed = await GroupNamesAsync();
        Assert.Contains("Ops", listed);
        Assert.Contains("Administrators", listed);
        Assert.DoesNotContain("Everyone", listed);

        JsonElement set = (await _web.CallAsync(
            "/api/admin/groups/set",
            admin,
            ("group", "Ops"),
            ("description", "day shift"),
            ("members", user)
        )).EnsureOk().Response;
        Assert.Equal("day shift", set.GetProperty("description").GetString());
        Assert.Equal([user], Strings(set.GetProperty("members")));
        Assert.Contains("Ops", await UserGroupsAsync(user));

        (await _web.CallAsync("/api/admin/groups/set", admin, ("group", "Ops"), ("newGroup", "Operations"))).EnsureOk();
        (await _web.CallAsync("/api/admin/groups/get", admin, ("group", "Ops")))
            .AssertError("No such group exists: Ops");
        JsonElement renamed = (await _web.CallAsync("/api/admin/groups/get", admin, ("group", "Operations")))
            .EnsureOk().Response;
        Assert.Equal([user], Strings(renamed.GetProperty("members")));

        (await _web.CallAsync("/api/admin/groups/delete", admin, ("group", "Operations"))).EnsureOk();
        Assert.DoesNotContain("Operations", await GroupNamesAsync());
        Assert.DoesNotContain("Operations", await UserGroupsAsync(user));
    }

    [Fact]
    public async Task CreatingAGroupThatExists_IsRefused()
    {
        string admin = await _web.AdminTokenAsync();
        (await _web.CallAsync("/api/admin/groups/create", admin, ("group", "Twice"))).EnsureOk();

        ApiReply again = await _web.CallAsync("/api/admin/groups/create", admin, ("group", "twice"));

        again.AssertError("Group already exists: twice");
    }

    [Theory]
    [InlineData("Everyone")]
    [InlineData("Administrators")]
    [InlineData("DNS Administrators")]
    [InlineData("DHCP Administrators")]
    public async Task BuiltInGroup_CannotBeDeleted(string group)
    {
        string admin = await _web.AdminTokenAsync();

        ApiReply reply = await _web.CallAsync("/api/admin/groups/delete", admin, ("group", group));

        reply.AssertError(Denied);
    }

    [Fact]
    public async Task SettingAdministratorsMembers_KeepsTheAdminWhoSetIt()
    {
        string admin = await _web.AdminTokenAsync();
        string user = await _web.CreateUserAsync("grp-new-admin");

        JsonElement set = (await _web.CallAsync(
            "/api/admin/groups/set",
            admin,
            ("group", "Administrators"),
            ("members", user)
        )).EnsureOk().Response;

        Assert.Equal(["admin", user], Strings(set.GetProperty("members")).Order());
        (await _web.CallAsync("/api/admin/groups/set", admin, ("group", "Administrators"), ("members", "admin")))
            .EnsureOk();
    }

    [Fact]
    public async Task GroupPermission_GrantsASectionToItsMembers()
    {
        string admin = await _web.AdminTokenAsync();
        string user = await _web.CreateUserAsync("grp-settings-viewer");
        (await _web.CallAsync("/api/admin/groups/create", admin, ("group", "Settings Viewers"))).EnsureOk();
        (await _web.CallAsync("/api/admin/groups/set", admin, ("group", "Settings Viewers"), ("members", user)))
            .EnsureOk();
        string session = await _web.SignInAsync(user);
        (await _web.CallAsync("/api/settings/get", session)).AssertError(Denied);

        (await _web.CallAsync(
            "/api/admin/permissions/set",
            admin,
            ("section", "Settings"),
            (
                "groupPermissions",
                "Administrators|true|true|true|DNS Administrators|true|true|true|Settings Viewers|true|false|false"
            )
        )).EnsureOk();

        (await _web.CallAsync("/api/settings/get", session)).EnsureOk();
        (await _web.CallAsync("/api/settings/set", session, ("cacheMaximumEntries", "1000"))).AssertError(Denied);
    }

    /// <summary>Users hash by name, so a grant has to follow a renamed user without a restart.</summary>
    [Fact]
    public async Task RenamingAUser_KeepsTheirOwnGrant()
    {
        string admin = await _web.AdminTokenAsync();
        string user = await _web.CreateUserAsync("grp-renamed-user");
        (await _web.CallAsync(
            "/api/admin/permissions/set",
            admin,
            ("section", "Logs"),
            ("userPermissions", user + "|true|true|true")
        )).EnsureOk();

        (await _web.SetUserAsync(user, ("newUser", "grp-renamed-user-2"))).EnsureOk();

        string session = await _web.SignInAsync("grp-renamed-user-2");
        (await _web.CallAsync("/api/logs/deleteAll", session)).EnsureOk();
    }

    /// <summary>Groups hash by name, so a grant has to follow a renamed group without a restart.</summary>
    [Fact]
    public async Task RenamingAGroup_KeepsItsGrant()
    {
        string admin = await _web.AdminTokenAsync();
        string user = await _web.CreateUserAsync("grp-renamed-member");
        (await _web.CallAsync("/api/admin/groups/create", admin, ("group", "Log Cleaners"))).EnsureOk();
        (await _web.CallAsync("/api/admin/groups/set", admin, ("group", "Log Cleaners"), ("members", user)))
            .EnsureOk();
        (await _web.CallAsync(
            "/api/admin/permissions/set",
            admin,
            ("section", "Logs"),
            ("groupPermissions", "Administrators|true|true|true|Everyone|true|false|false|Log Cleaners|true|true|true")
        )).EnsureOk();

        (await _web.CallAsync("/api/admin/groups/set", admin, ("group", "Log Cleaners"), ("newGroup", "Log Sweepers")))
            .EnsureOk();

        string session = await _web.SignInAsync(user);
        (await _web.CallAsync("/api/logs/deleteAll", session)).EnsureOk();
    }

    [Fact]
    public async Task SettingGroupPermissions_AlwaysKeepsAdministratorsAndDnsAdministratorsFullOnZones()
    {
        string admin = await _web.AdminTokenAsync();

        JsonElement set = (await _web.CallAsync(
            "/api/admin/permissions/set",
            admin,
            ("section", "Zones"),
            ("groupPermissions", "Everyone|true|false|false")
        )).EnsureOk().Response;

        JsonElement groups = set.GetProperty("groupPermissions");
        AssertFlags(groups, "Administrators", true, true, true);
        AssertFlags(groups, "DNS Administrators", true, true, true);
        AssertFlags(groups, "Everyone", true, false, false);
    }

    [Fact]
    public async Task ChangingPermissions_NeedsDeleteOnAdministration()
    {
        string admin = await _web.AdminTokenAsync();
        string user = await _web.CreateUserAsync("grp-admin-editor");
        (await _web.CallAsync(
            "/api/admin/permissions/set",
            admin,
            ("section", "Administration"),
            ("userPermissions", user + "|true|true|false")
        )).EnsureOk();
        string session = await _web.SignInAsync(user);

        (await _web.CallAsync("/api/admin/permissions/get", session, ("section", "Settings"))).EnsureOk();
        (await _web.CallAsync("/api/admin/groups/create", session, ("group", "Editors Made"))).EnsureOk();
        (await _web.CallAsync("/api/admin/groups/delete", session, ("group", "Editors Made"))).AssertError(Denied);
        (await _web.CallAsync(
            "/api/admin/permissions/set",
            session,
            ("section", "Settings"),
            ("userPermissions", user + "|true|true|true")
        )).AssertError(Denied);
    }

    [Fact]
    public async Task ZonePermission_LetsAUserEditOneZoneOnly()
    {
        string admin = await _web.AdminTokenAsync();
        string user = await _web.CreateUserAsync("grp-zone-editor");
        (await _web.CallAsync("/api/zones/create", admin, ("zone", "granted.test"), ("type", "Primary"))).EnsureOk();
        (await _web.CallAsync("/api/zones/create", admin, ("zone", "withheld.test"), ("type", "Primary"))).EnsureOk();

        JsonElement set = (await _web.CallAsync(
            "/api/zones/permissions/set",
            admin,
            ("zone", "granted.test"),
            ("userPermissions", user + "|true|true|false")
        )).EnsureOk().Response;
        Assert.Equal("granted.test", set.GetProperty("subItem").GetString());

        string session = await _web.SignInAsync(user);
        ApiReply granted = await AddAddressAsync(session, "granted.test");
        ApiReply withheld = await AddAddressAsync(session, "withheld.test");
        ApiReply deleteZone = await _web.CallAsync("/api/zones/delete", session, ("zone", "granted.test"));
        JsonElement listed = (await _web.CallAsync("/api/zones/list", session)).EnsureOk().Response;
        string[] zones = Names(listed.GetProperty("zones"));

        granted.EnsureOk();
        withheld.AssertError(Denied);
        deleteZone.AssertError(Denied);
        Assert.Contains("granted.test", zones);
        Assert.DoesNotContain("withheld.test", zones);
    }

    [Fact]
    public async Task ZonePermissionsEndpoint_IsRefusedToAUserWhoCannotModifyZones()
    {
        string admin = await _web.AdminTokenAsync();
        string user = await _web.CreateUserAsync("grp-zone-viewer");
        (await _web.CallAsync("/api/zones/create", admin, ("zone", "viewed.test"), ("type", "Primary"))).EnsureOk();
        string session = await _web.SignInAsync(user);

        ApiReply reply = await _web.CallAsync(
            "/api/zones/permissions/set",
            session,
            ("zone", "viewed.test"),
            ("userPermissions", user + "|true|true|true")
        );

        reply.AssertError(Denied);
    }

    private Task<ApiReply> AddAddressAsync(string session, string zone) =>
        _web.CallAsync(
            "/api/zones/records/add",
            session,
            ("zone", zone),
            ("domain", "host." + zone),
            ("type", "A"),
            ("ipAddress", "192.0.2.1")
        );

    private async Task<string[]> GroupNamesAsync()
    {
        ApiReply reply = await _web.CallAsync("/api/admin/groups/list", await _web.AdminTokenAsync());
        return Names(reply.EnsureOk().Response.GetProperty("groups"));
    }

    private async Task<string[]> UserGroupsAsync(string user) =>
        Strings((await _web.GetUserAsync(user)).EnsureOk().Response.GetProperty("memberOfGroups"));

    private static string[] Names(JsonElement array) =>
        [.. array.EnumerateArray().Select(static item => item.GetProperty("name").GetString() ?? "")];

    private static string[] Strings(JsonElement array) =>
        [.. array.EnumerateArray().Select(static item => item.GetString() ?? "")];

    private static void AssertFlags(JsonElement groups, string name, bool view, bool modify, bool delete)
    {
        JsonElement group = groups.EnumerateArray().Single(item => item.GetProperty("name").GetString() == name);
        Assert.Equal(view, group.GetProperty("canView").GetBoolean());
        Assert.Equal(modify, group.GetProperty("canModify").GetBoolean());
        Assert.Equal(delete, group.GetProperty("canDelete").GetBoolean());
    }
}
