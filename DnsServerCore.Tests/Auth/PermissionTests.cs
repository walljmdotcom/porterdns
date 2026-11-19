using System.Text.Json;
using System.Threading.Tasks;
using Xunit;

namespace DnsServerCore.Tests.Auth;

/// <summary>Section permissions from the default groups, checked through the HTTP API.</summary>
public sealed class PermissionTests : IClassFixture<RunningWebService>
{
    private const string Denied = "Access was denied.";

    private readonly WebServiceHarness _web;

    public PermissionTests(RunningWebService running)
    {
        _web = running.Harness;
    }

    [Fact]
    public async Task NewUser_CanViewZonesButNotSettingsOrAdministration()
    {
        string user = await _web.CreateUserAsync("perm-everyone");
        string session = await _web.SignInAsync(user);

        ApiReply zones = await _web.CallAsync("/api/zones/list", session);
        ApiReply settings = await _web.CallAsync("/api/settings/get", session);
        ApiReply users = await _web.CallAsync("/api/admin/users/list", session);

        zones.EnsureOk();
        settings.AssertError(Denied);
        users.AssertError(Denied);
    }

    [Fact]
    public async Task NewUser_CannotCreateAZone()
    {
        string user = await _web.CreateUserAsync("perm-no-modify");
        string session = await _web.SignInAsync(user);

        ApiReply reply = await _web.CallAsync(
            "/api/zones/create",
            session,
            ("zone", "perm.example"),
            ("type", "Primary")
        );

        reply.AssertError(Denied);
    }

    [Fact]
    public async Task SessionInfo_ListsTheUsersPermissions()
    {
        string user = await _web.CreateUserAsync("perm-info");
        string session = await _web.SignInAsync(user);

        JsonElement permissions = (await _web.CallAsync("/api/user/session/get", session)).EnsureOk()
            .Root.GetProperty("info").GetProperty("permissions");

        AssertSection(permissions, "Zones", view: true, modify: false, delete: false);
        AssertSection(permissions, "Settings", view: false, modify: false, delete: false);
        AssertSection(permissions, "Administration", view: false, modify: false, delete: false);
    }

    [Fact]
    public async Task DnsAdministrators_GetSettingsButNotAdministration()
    {
        string user = await _web.CreateUserAsync("perm-dns-admin");
        (await _web.SetUserAsync(user, ("memberOfGroups", "DNS Administrators"))).EnsureOk();
        string session = await _web.SignInAsync(user);

        ApiReply settings = await _web.CallAsync("/api/settings/get", session);
        ApiReply users = await _web.CallAsync("/api/admin/users/list", session);

        settings.EnsureOk();
        users.AssertError(Denied);
    }

    [Fact]
    public async Task UserPermission_GrantsASectionToOneUser()
    {
        string user = await _web.CreateUserAsync("perm-direct");
        string session = await _web.SignInAsync(user);

        (await _web.CallAsync(
            "/api/admin/permissions/set",
            await _web.AdminTokenAsync(),
            ("section", "Administration"),
            ("userPermissions", user + "|true|false|false")
        )).EnsureOk();
        ApiReply list = await _web.CallAsync("/api/admin/users/list", session);
        ApiReply create = await _web.CallAsync(
            "/api/admin/users/create",
            session,
            ("user", "perm-made"),
            ("pass", "x")
        );

        list.EnsureOk();
        create.AssertError(Denied);
    }

    /// <summary>An API token acts with every permission its user has.</summary>
    [Fact]
    public async Task ApiToken_HasItsUsersFullPermissions()
    {
        string token = (await _web.CallAsync(
            "/api/user/createToken",
            null,
            ("user", "admin"),
            ("pass", WebServiceHarness.AdminPassword),
            ("tokenName", "admin-script")
        )).EnsureOk().Token;

        (await _web.CallAsync("/api/admin/users/list", token)).EnsureOk();
        (await _web.CallAsync("/api/settings/get", token)).EnsureOk();
    }

    private static void AssertSection(JsonElement permissions, string section, bool view, bool modify, bool delete)
    {
        JsonElement flags = permissions.GetProperty(section);
        Assert.Equal(view, flags.GetProperty("canView").GetBoolean());
        Assert.Equal(modify, flags.GetProperty("canModify").GetBoolean());
        Assert.Equal(delete, flags.GetProperty("canDelete").GetBoolean());
    }
}
