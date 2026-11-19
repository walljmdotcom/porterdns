using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using DnsServerCore.Auth;
using DnsServerCore.Tests.Auth;
using Xunit;

namespace DnsServerCore.Tests.Api;

/// <summary>
/// Users, groups, and grants through /api/v1, which keep the rules the old API enforces: built-in groups stay,
/// administrators can't lock themselves out, and Keycloak and the group map own what they manage.
/// </summary>
public sealed class UserAdminTests : IClassFixture<RunningWebService>
{
    private static readonly object[] None = [];

    private readonly WebServiceHarness _web;

    public UserAdminTests(RunningWebService running)
    {
        _web = running.Harness;
    }

    [Fact]
    public async Task Users_CreateGetChangeAndDelete()
    {
        V1Reply created = await AsAdminAsync(
            HttpMethod.Post,
            "users",
            new
            {
                username = "UA-Made",
                displayName = "Made",
                password = "made-password",
                groups = new[] { "DNS Administrators" },
            }
        );

        created.Expect(HttpStatusCode.Created);
        Assert.Equal("ua-made", created.Json.GetProperty("username").GetString());
        Assert.Equal("local", created.Json.GetProperty("type").GetString());
        Assert.Equal(["DNS Administrators", "Everyone"], Strings(created.Json.GetProperty("groups")));
        Assert.True(Flag(created.Json, "zones", "delete"));
        Assert.Equal(JsonValueKind.Null, created.Json.GetProperty("lastSignInAt").ValueKind);
        (await AsAdminAsync(HttpMethod.Post, "users", new { username = "ua-made", password = "x" }))
            .Expect(HttpStatusCode.Conflict, "conflict");

        string session = await _web.ConsoleSignInAsync("ua-made", "made-password");
        JsonElement listed = Assert.Single(
            Items(await AsAdminAsync(HttpMethod.Get, "users")),
            item => item.GetProperty("username").GetString() == "ua-made"
        );
        Assert.Equal("127.0.0.1", listed.GetProperty("lastSignInFrom").GetString());
        Assert.False(listed.TryGetProperty("permissions", out _));

        V1Reply changed = await AsAdminAsync(
            HttpMethod.Patch,
            "users/ua-made",
            new
            {
                username = "ua-renamed",
                displayName = (string?)null,
                password = "renamed-password",
                groups = Array.Empty<string>(),
            }
        );

        changed.Expect(HttpStatusCode.OK);
        Assert.Equal("ua-renamed", changed.Json.GetProperty("username").GetString());
        Assert.Equal("ua-renamed", changed.Json.GetProperty("displayName").GetString());
        Assert.Equal(["Everyone"], Strings(changed.Json.GetProperty("groups")));
        (await AsAdminAsync(HttpMethod.Get, "users/ua-made")).Expect(HttpStatusCode.NotFound, "not-found");
        (await _web.V1Async(HttpMethod.Get, "me", session: session)).Expect(HttpStatusCode.Unauthorized);
        string renamed = await _web.ConsoleSignInAsync("ua-renamed", "renamed-password");

        (await AsAdminAsync(HttpMethod.Delete, "users/ua-renamed")).Expect(HttpStatusCode.NoContent);
        (await _web.V1Async(HttpMethod.Get, "me", session: renamed)).Expect(HttpStatusCode.Unauthorized);
        (await AsAdminAsync(HttpMethod.Delete, "users/ua-renamed")).Expect(HttpStatusCode.NotFound);
    }

    [Theory]
    [InlineData("""{"username":"","password":"p"}""", "username")]
    [InlineData("""{"username":"has space","password":"p"}""", "username")]
    [InlineData("""{"username":"ua-nopass"}""", "password")]
    [InlineData("""{"username":"ua-badgroup","password":"p","groups":["No Such Group"]}""", "groups")]
    public async Task CreatingAUser_WithBadFields_NamesThem(string body, string field)
    {
        StringContent content = new(body, Encoding.UTF8, "application/json");

        V1Reply reply = await AsAdminAsync(HttpMethod.Post, "users", content);

        reply.Expect(HttpStatusCode.UnprocessableEntity, "validation-failed");
        Assert.True(reply.Json.GetProperty("errors").TryGetProperty(field, out _), reply.ToString());
    }

    [Fact]
    public async Task AnAdmin_CantDeleteOrDisableTheirOwnAccount_OrLeaveAdministrators()
    {
        string user = await _web.CreateUserAsync("ua-self-admin");
        (await _web.SetUserAsync(user, ("memberOfGroups", "Administrators"))).EnsureOk();
        string session = await _web.ConsoleSignInAsync(user);

        (await _web.V1Async(HttpMethod.Delete, "users/" + user, session: session))
            .Expect(HttpStatusCode.Conflict, "conflict");
        (await _web.V1Async(HttpMethod.Patch, "users/" + user, new { disabled = true }, session))
            .Expect(HttpStatusCode.Conflict, "conflict");

        V1Reply groups = await _web.V1Async(HttpMethod.Patch, "users/" + user, new { groups = None }, session);

        groups.Expect(HttpStatusCode.OK);
        Assert.Equal(["Administrators", "Everyone"], Strings(groups.Json.GetProperty("groups")));
        Assert.False(UserNamed(user).Disabled);
    }

    [Fact]
    public async Task DisablingAUser_EndsTheirSessions_AndTheyCantSignIn()
    {
        string user = await _web.CreateUserAsync("ua-disabled");
        string session = await _web.ConsoleSignInAsync(user);

        (await AsAdminAsync(HttpMethod.Patch, "users/" + user, new { disabled = true })).Expect(HttpStatusCode.OK);

        (await _web.V1Async(HttpMethod.Get, "me", session: session)).Expect(HttpStatusCode.Unauthorized);
        Assert.DoesNotContain(
            _web.AuthManager.Sessions,
            s => (s.Type == UserSessionType.Console) && (s.User.Username == user)
        );
        (await _web.V1Async(
            HttpMethod.Post,
            "auth/local",
            new { username = user, password = WebServiceHarness.UserPassword }
        )).Expect(HttpStatusCode.Forbidden, "account-disabled");
    }

    /// <summary>A reset is the answer to a compromised account, so it signs the user out everywhere.</summary>
    [Fact]
    public async Task APasswordReset_EndsTheUsersSessions_AndKeepsTheirTokens()
    {
        string user = await _web.CreateUserAsync("ua-reset");
        string console = await _web.ConsoleSignInAsync(user);
        string oldSession = await _web.SignInAsync(user);
        string oldToken = (await _web.CallAsync(
            "/api/user/createToken",
            null,
            ("user", user),
            ("pass", WebServiceHarness.UserPassword),
            ("tokenName", "ua-reset-script")
        )).EnsureOk().Token;
        (_, string token) = await _web.CreateApiTokenAsync(console, new { dashboard = WebServiceHarness.Flags(true) });

        (await AsAdminAsync(HttpMethod.Patch, "users/" + user, new { password = "reset-password" }))
            .Expect(HttpStatusCode.OK);

        (await _web.V1Async(HttpMethod.Get, "me", session: console)).Expect(HttpStatusCode.Unauthorized);
        Assert.Equal("invalid-token", (await _web.CallAsync("/api/user/session/get", oldSession)).Status);
        (await _web.CallAsync("/api/user/session/get", oldToken)).EnsureOk();
        (await _web.V1WithTokenAsync(HttpMethod.Get, "me", token)).Expect(HttpStatusCode.OK);
        (await _web.V1Async(HttpMethod.Get, "me", session: await _web.AdminSessionAsync())).Expect(HttpStatusCode.OK);
        await _web.ConsoleSignInAsync(user, "reset-password");
    }

    [Fact]
    public async Task TwoFactor_CanOnlyBeTurnedOffByAnAdmin()
    {
        string user = await _web.CreateUserAsync("ua-totp");
        await _web.EnableTwoFactorAsync(user);

        (await AsAdminAsync(HttpMethod.Patch, "users/" + user, new { totpEnabled = true })).Expect(HttpStatusCode.OK);
        V1Reply off = await AsAdminAsync(HttpMethod.Patch, "users/" + user, new { totpEnabled = false });
        Assert.False(off.Expect(HttpStatusCode.OK).Json.GetProperty("totpEnabled").GetBoolean());

        V1Reply on = await AsAdminAsync(HttpMethod.Patch, "users/" + user, new { totpEnabled = true });
        on.Expect(HttpStatusCode.UnprocessableEntity, "validation-failed");
        Assert.True(on.Json.GetProperty("errors").TryGetProperty("totpEnabled", out _));
        await _web.ConsoleSignInAsync(user);
    }

    [Fact]
    public async Task KeycloakOwnsAKeycloakUsersNamePasswordAndMappedGroups()
    {
        (await _web.CallAsync(
            "/api/admin/sso/set",
            await _web.AdminTokenAsync(),
            ("ssoAllowSignup", "true"),
            ("ssoAllowSignupOnlyForMappedUsers", "false"),
            ("ssoGroupMap", "porter-admins|Administrators")
        )).EnsureOk();
        SsoOutcome sso = await _web.FinishSsoLoginAsync(
            new Claim("sub", "sub-ua-sso"),
            new Claim("email", "ua-sso@example.test"),
            new Claim("name", "Keycloak Person")
        );
        Assert.Null(sso.Error);

        try
        {
            V1Reply reply = await AsAdminAsync(
                HttpMethod.Patch,
                "users/ua-sso@example.test",
                new { username = "renamed", displayName = "Other", password = "p", groups = new[] { "Administrators" } }
            );

            reply.Expect(HttpStatusCode.UnprocessableEntity, "validation-failed");
            JsonElement errors = reply.Json.GetProperty("errors");
            foreach (string field in (string[])["username", "displayName", "password", "groups"])
                Assert.True(errors.TryGetProperty(field, out _), field + ": " + reply);

            (await AsAdminAsync(
                HttpMethod.Patch,
                "users/ua-sso@example.test",
                new { displayName = "Keycloak Person", disabled = false }
            )).Expect(HttpStatusCode.OK);
        }
        finally
        {
            (await _web.CallAsync("/api/admin/sso/set", await _web.AdminTokenAsync(), ("ssoGroupMap", ""))).EnsureOk();
        }
    }

    [Fact]
    public async Task RenamingAUserOrAGroup_KeepsTheirGrants()
    {
        string user = await _web.CreateUserAsync("ua-rename-grant");
        string member = await _web.CreateUserAsync("ua-rename-member");
        (await AsAdminAsync(HttpMethod.Post, "groups", new { name = "Log Readers" })).Expect(HttpStatusCode.Created);
        (await AsAdminAsync(HttpMethod.Patch, "groups/Log Readers", new { members = new[] { member } }))
            .Expect(HttpStatusCode.OK);
        Group readers = _web.AuthManager.GetGroup("Log Readers") ?? throw new InvalidOperationException("No group.");
        _web.AuthManager.SetPermission(PermissionSection.Settings, UserNamed(user), PermissionFlag.View);
        _web.AuthManager.SetPermission(PermissionSection.Settings, readers, PermissionFlag.View);

        (await AsAdminAsync(HttpMethod.Patch, "users/" + user, new { username = "ua-renamed-grant" }))
            .Expect(HttpStatusCode.OK);
        (await AsAdminAsync(HttpMethod.Patch, "groups/Log Readers", new { name = "Settings Readers" }))
            .Expect(HttpStatusCode.OK);

        AuthManager auth = _web.AuthManager;
        Assert.True(auth.IsPermitted(PermissionSection.Settings, UserNamed("ua-renamed-grant"), PermissionFlag.View));
        Assert.True(auth.IsPermitted(PermissionSection.Settings, UserNamed(member), PermissionFlag.View));
    }

    [Fact]
    public async Task Groups_CreateGetChangeMembersRenameAndDelete()
    {
        string user = await _web.CreateUserAsync("ua-group-member");

        V1Reply created = await AsAdminAsync(HttpMethod.Post, "groups", new { name = "Ops", description = "night" });
        Assert.False(created.Expect(HttpStatusCode.Created).Json.GetProperty("builtIn").GetBoolean());
        (await AsAdminAsync(HttpMethod.Post, "groups", new { name = "ops" }))
            .Expect(HttpStatusCode.Conflict, "conflict");

        V1Reply changed = await AsAdminAsync(
            HttpMethod.Patch,
            "groups/Ops",
            new { name = "Operations", description = (string?)null, members = new[] { user } }
        );

        changed.Expect(HttpStatusCode.OK);
        Assert.Equal("Operations", changed.Json.GetProperty("name").GetString());
        Assert.Equal("", changed.Json.GetProperty("description").GetString());
        Assert.Equal([user], Strings(changed.Json.GetProperty("members")));
        Assert.Equal(1, changed.Json.GetProperty("memberCount").GetInt32());

        JsonElement[] groups = Items(await AsAdminAsync(HttpMethod.Get, "groups"));
        Assert.Contains(groups, g => (Name(g) == "Everyone") && g.GetProperty("builtIn").GetBoolean());
        Assert.Contains(groups, g => Name(g) == "Operations");

        (await AsAdminAsync(HttpMethod.Delete, "groups/Operations")).Expect(HttpStatusCode.NoContent);
        (await AsAdminAsync(HttpMethod.Get, "groups/Operations")).Expect(HttpStatusCode.NotFound);
        Assert.DoesNotContain(UserNamed(user).MemberOfGroups, group => group.Name == "Operations");
    }

    [Theory]
    [InlineData("Everyone")]
    [InlineData("Administrators")]
    [InlineData("DNS Administrators")]
    [InlineData("DHCP Administrators")]
    public async Task ABuiltInGroup_CantBeRenamedOrDeleted(string group)
    {
        (await AsAdminAsync(HttpMethod.Delete, "groups/" + group)).Expect(HttpStatusCode.Conflict, "conflict");
        (await AsAdminAsync(HttpMethod.Patch, "groups/" + group, new { name = group + " 2" }))
            .Expect(HttpStatusCode.Conflict, "conflict");
        (await AsAdminAsync(HttpMethod.Patch, "groups/" + group, new { name = group, description = "kept" }))
            .Expect(HttpStatusCode.OK);
        Assert.NotNull(_web.AuthManager.GetGroup(group));
    }

    [Fact]
    public async Task SettingAdministratorsMembers_KeepsTheAdminWhoSetIt_AndEveryonesMembersCantChange()
    {
        string user = await _web.CreateUserAsync("ua-new-admin");

        V1Reply set = await AsAdminAsync(HttpMethod.Patch, "groups/Administrators", new { members = new[] { user } });

        Assert.Equal(["admin", user], Strings(set.Expect(HttpStatusCode.OK).Json.GetProperty("members")).Order());
        (await AsAdminAsync(HttpMethod.Patch, "groups/Administrators", new { members = new[] { "admin" } }))
            .Expect(HttpStatusCode.OK);
        (await AsAdminAsync(HttpMethod.Patch, "groups/Everyone", new { members = new[] { "admin" } }))
            .Expect(HttpStatusCode.Conflict, "conflict");
    }

    [Fact]
    public async Task SectionGrants_AreListedAndReplaced_KeepingTheBuiltInAdminsFull()
    {
        string user = await _web.CreateUserAsync("ua-dhcp-viewer");

        V1Reply replaced = await AsAdminAsync(
            HttpMethod.Put,
            "permissions/dhcp",
            Grants(user, true, false, false, new { name = "Everyone", view = false, modify = false, delete = false })
        );

        replaced.Expect(HttpStatusCode.OK);
        JsonElement groups = replaced.Json.GetProperty("groups");
        Assert.Equal("dhcp", replaced.Json.GetProperty("section").GetString());
        AssertGrant(groups, "name", "Administrators", true, true, true);
        AssertGrant(groups, "name", "DHCP Administrators", true, true, true);
        Assert.DoesNotContain(groups.EnumerateArray(), group => Name(group) == "Everyone");
        AssertGrant(replaced.Json.GetProperty("users"), "username", user, true, false, false);

        JsonElement dhcp = Assert.Single(
            Items(await AsAdminAsync(HttpMethod.Get, "permissions")),
            item => item.GetProperty("section").GetString() == "dhcp"
        );
        AssertGrant(dhcp.GetProperty("users"), "username", user, true, false, false);

        (await AsAdminAsync(HttpMethod.Put, "permissions/dhcp", Grants("ua-nobody", true, false, false)))
            .Expect(HttpStatusCode.UnprocessableEntity, "validation-failed");
        (await AsAdminAsync(HttpMethod.Put, "permissions/blocking", new { users = None, groups = None }))
            .Expect(HttpStatusCode.NotFound);
    }

    /// <summary>
    /// Every write that confers access needs delete on administration. With modify alone, joining Administrators,
    /// creating a user in it, or resetting an administrator's password would hand the caller full control.
    /// </summary>
    [Fact]
    public async Task ChangingGrantsUsersOrGroups_NeedsDeleteOnAdministration()
    {
        string user = await _web.CreateUserAsync("ua-grant-editor");
        string victim = await _web.CreateUserAsync("ua-grant-victim");
        _web.AuthManager.SetPermission(PermissionSection.Administration, UserNamed(user), PermissionFlag.ViewModify);
        string session = await _web.ConsoleSignInAsync(user);

        (await _web.V1Async(HttpMethod.Get, "permissions", session: session)).Expect(HttpStatusCode.OK);
        (await _web.V1Async(HttpMethod.Get, "users", session: session)).Expect(HttpStatusCode.OK);
        (await _web.V1Async(HttpMethod.Get, "groups", session: session)).Expect(HttpStatusCode.OK);

        (HttpMethod Method, string Path, object Body)[] writes =
        [
            (HttpMethod.Put, "permissions/settings", Grants(user, true, true, true)),
            (HttpMethod.Post, "groups", new { name = "Editors Made" }),
            (HttpMethod.Patch, "groups/Administrators", new { members = new[] { "admin", user } }),
            (HttpMethod.Patch, "users/" + user, new { groups = new[] { "Administrators" } }),
            (HttpMethod.Patch, "users/" + victim, new { password = "taken-over" }),
            (
                HttpMethod.Post,
                "users",
                new { username = "ua-made-admin", password = "x", groups = new[] { "Administrators" } }
            ),
            (HttpMethod.Delete, "groups/DNS Administrators", new { }),
        ];

        foreach ((HttpMethod method, string path, object body) in writes)
        {
            V1Reply reply = await _web.V1Async(method, path, method == HttpMethod.Delete ? null : body, session);

            reply.Expect(HttpStatusCode.Forbidden, "forbidden");
            Assert.Equal("delete", reply.Json.GetProperty("required").GetProperty("flag").GetString());
        }

        Assert.DoesNotContain(
            UserNamed(user).MemberOfGroups,
            static group => group.Name == "Administrators"
        );
    }

    [Fact]
    public async Task AZoneGrant_LetsAUserReadAndChangeThatZonesGrantsOnly()
    {
        string adminToken = await _web.AdminTokenAsync();
        string user = await _web.CreateUserAsync("ua-zone-editor");
        _web.AuthManager.SetPermission(PermissionSection.Zones, UserNamed(user), PermissionFlag.ViewModify);
        (await _web.CallAsync("/api/zones/create", adminToken, ("zone", "ua-granted.test"), ("type", "Primary")))
            .EnsureOk();
        (await _web.CallAsync("/api/zones/create", adminToken, ("zone", "ua-withheld.test"), ("type", "Primary")))
            .EnsureOk();
        string session = await _web.ConsoleSignInAsync(user);
        const string Granted = "zones/ua-granted.test/permissions";

        V1Reply before = await _web.V1Async(HttpMethod.Get, Granted, session: session);
        before.Expect(HttpStatusCode.Forbidden, "forbidden");
        Assert.Equal("ua-granted.test", before.Json.GetProperty("required").GetProperty("zone").GetString());

        V1Reply granted = await AsAdminAsync(HttpMethod.Put, Granted, Grants(user, true, true, true));
        granted.Expect(HttpStatusCode.OK);
        AssertGrant(granted.Json.GetProperty("groups"), "name", "Administrators", true, true, true);
        AssertGrant(granted.Json.GetProperty("groups"), "name", "DNS Administrators", true, true, true);

        V1Reply read = await _web.V1Async(HttpMethod.Get, "zones/UA-Granted.test./permissions", session: session);
        AssertGrant(read.Expect(HttpStatusCode.OK).Json.GetProperty("users"), "username", user, true, true, true);
        (await _web.V1Async(HttpMethod.Get, "zones/ua-withheld.test/permissions", session: session))
            .Expect(HttpStatusCode.Forbidden, "forbidden");

        (await _web.V1Async(HttpMethod.Put, Granted, Grants(user, true, false, false), session))
            .Expect(HttpStatusCode.OK);
        (await _web.V1Async(HttpMethod.Put, Granted, Grants(user, true, true, true), session))
            .Expect(HttpStatusCode.Forbidden, "forbidden");
        (await _web.CallAsync(
            "/api/zones/records/add",
            await _web.SignInAsync(user),
            ("zone", "ua-granted.test"),
            ("domain", "host.ua-granted.test"),
            ("type", "A"),
            ("ipAddress", "192.0.2.1")
        )).AssertError("Access was denied.");
    }

    [Fact]
    public async Task TheUsersEndpoints_NeedTheAdministrationSection()
    {
        string session = await _web.ConsoleSignInAsync(await _web.CreateUserAsync("ua-plain"));

        foreach (string path in (string[])["users", "groups", "permissions", "settings/sign-in"])
            (await _web.V1Async(HttpMethod.Get, path, session: session)).Expect(HttpStatusCode.Forbidden, "forbidden");

        (await _web.V1Async(HttpMethod.Post, "users", new { username = "x", password = "y" }, session))
            .Expect(HttpStatusCode.Forbidden, "forbidden");
    }

    private async Task<V1Reply> AsAdminAsync(HttpMethod method, string path, object? body = null) =>
        await _web.V1Async(method, path, body, await _web.AdminSessionAsync());

    private User UserNamed(string username) =>
        _web.AuthManager.GetUser(username) ?? throw new InvalidOperationException("No user " + username + ".");

    private static object Grants(string username, bool view, bool modify, bool delete, params object[] groups) =>
        new { users = new[] { new { username, view, modify, delete } }, groups };

    private static bool Flag(JsonElement user, string section, string flag) =>
        user.GetProperty("permissions").GetProperty(section).GetProperty(flag).GetBoolean();

    private static string? Name(JsonElement item) => item.GetProperty("name").GetString();

    private static JsonElement[] Items(V1Reply reply) =>
        [.. reply.Expect(HttpStatusCode.OK).Json.GetProperty("items").EnumerateArray()];

    private static string[] Strings(JsonElement array) =>
        [.. array.EnumerateArray().Select(static item => item.GetString() ?? "")];

    private static void AssertGrant(JsonElement grants, string key, string name, bool view, bool modify, bool delete)
    {
        JsonElement grant = Assert.Single(grants.EnumerateArray(), item => item.GetProperty(key).GetString() == name);
        Assert.Equal(view, grant.GetProperty("view").GetBoolean());
        Assert.Equal(modify, grant.GetProperty("modify").GetBoolean());
        Assert.Equal(delete, grant.GetProperty("delete").GetBoolean());
    }
}
