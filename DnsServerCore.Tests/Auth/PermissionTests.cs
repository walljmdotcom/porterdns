using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using Xunit;

namespace DnsServerCore.Tests.Auth;

/// <summary>Section permissions from the default groups, checked through /api/v1.</summary>
public sealed class PermissionTests : IClassFixture<RunningWebService>
{
    private readonly WebServiceHarness _web;

    public PermissionTests(RunningWebService running)
    {
        _web = running.Harness;
    }

    [Fact]
    public async Task NewUser_CanViewZonesButNotSettingsOrAdministration()
    {
        string session = await _web.ConsoleSignInAsync(await _web.CreateUserAsync("perm-everyone"));

        V1Reply zones = await _web.V1Async(HttpMethod.Get, "zones", session: session);
        V1Reply settings = await _web.V1Async(HttpMethod.Get, "settings/server", session: session);
        V1Reply users = await _web.V1Async(HttpMethod.Get, "users", session: session);

        zones.Expect(HttpStatusCode.OK);
        settings.Expect(HttpStatusCode.Forbidden, "forbidden");
        users.Expect(HttpStatusCode.Forbidden, "forbidden");
    }

    [Fact]
    public async Task NewUser_CannotCreateAZone()
    {
        string session = await _web.ConsoleSignInAsync(await _web.CreateUserAsync("perm-no-modify"));

        V1Reply reply = await _web.V1Async(
            HttpMethod.Post,
            "zones",
            new { name = "perm.example", type = "primary" },
            session
        );

        reply.Expect(HttpStatusCode.Forbidden, "forbidden");
    }

    [Fact]
    public async Task Me_ListsTheUsersPermissions()
    {
        string session = await _web.ConsoleSignInAsync(await _web.CreateUserAsync("perm-info"));

        JsonElement permissions = (await _web.V1Async(HttpMethod.Get, "me", session: session))
            .Expect(HttpStatusCode.OK).Json.GetProperty("permissions");

        AssertSection(permissions, "zones", view: true, modify: false, delete: false);
        AssertSection(permissions, "settings", view: false, modify: false, delete: false);
        AssertSection(permissions, "administration", view: false, modify: false, delete: false);
    }

    [Fact]
    public async Task DnsAdministrators_GetSettingsButNotAdministration()
    {
        string user = await _web.CreateUserAsync("perm-dns-admin");
        (await _web.PatchUserAsync(user, new { groups = new[] { "DNS Administrators" } })).Expect(HttpStatusCode.OK);
        string session = await _web.ConsoleSignInAsync(user);

        V1Reply settings = await _web.V1Async(HttpMethod.Get, "settings/server", session: session);
        V1Reply users = await _web.V1Async(HttpMethod.Get, "users", session: session);

        settings.Expect(HttpStatusCode.OK);
        users.Expect(HttpStatusCode.Forbidden, "forbidden");
    }

    private static void AssertSection(JsonElement permissions, string section, bool view, bool modify, bool delete)
    {
        JsonElement flags = permissions.GetProperty(section);
        Assert.Equal(view, flags.GetProperty("view").GetBoolean());
        Assert.Equal(modify, flags.GetProperty("modify").GetBoolean());
        Assert.Equal(delete, flags.GetProperty("delete").GetBoolean());
    }
}
