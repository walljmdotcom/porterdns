using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using DnsServerCore.Auth;
using DnsServerCore.Dns.ZoneManagers;
using DnsServerCore.Tests.Auth;
using DnsServerCore.Tests.Blocking;
using Xunit;

namespace DnsServerCore.Tests.Api;

/// <summary>
/// Restoring each part of a backup replaces that part with the backup's copy. Each test has a server of its own,
/// since a restore changes it.
/// </summary>
public sealed class BackupRestoreTests
{
    private static readonly TimeSpan RestartTimeout = TimeSpan.FromSeconds(60);

    [Fact]
    public async Task RestoringZones_PutsBackTheBackedUpZones_AndDropsLaterOnes()
    {
        await using WebServiceHarness web = await WebServiceHarness.StartAsync();
        AuthZoneManager zones = web.DnsServer.AuthZoneManager;
        zones.CreatePrimaryZone("kept.test", false);
        byte[] zip = await BackupCalls.TakeAsync(web, "zones");

        zones.DeleteZone("kept.test");
        await zones.SaveZoneAsync("kept.test");
        zones.CreatePrimaryZone("added.test", false);
        await zones.SaveZoneAsync("added.test");

        V1Reply reply = (await BackupCalls.RestoreAsync(web, zip, "zones")).Expect(HttpStatusCode.OK);

        Assert.Equal(["zones"], Strings(reply.Json.GetProperty("parts")));
        Assert.False(reply.Json.GetProperty("restarting").GetBoolean());
        Assert.NotNull(zones.GetAuthZoneInfo("kept.test"));
        Assert.Null(zones.GetAuthZoneInfo("added.test"));
        Assert.Equal(["kept.test"], await Zones.ZoneStore.NamesAsync(web.WebService.ConfigFolder));
    }

    [Fact]
    public async Task RestoringSettings_PutsThemBack_AndRestartsTheServices()
    {
        await using WebServiceHarness web = await WebServiceHarness.StartAsync();
        Dictionary<string, object?> cache = SettingsCalls.Editable(await SettingsCalls.GetAsync(web, "cache"));
        cache["maximumTtl"] = 12345;
        (await SettingsCalls.PutAsync(web, "cache", cache)).Expect(HttpStatusCode.OK);
        byte[] zip = await BackupCalls.TakeAsync(web, "settings");

        cache["maximumTtl"] = 54321;
        (await SettingsCalls.PutAsync(web, "cache", cache)).Expect(HttpStatusCode.OK);

        V1Reply reply = (await BackupCalls.RestoreAsync(web, zip, "settings")).Expect(HttpStatusCode.OK);
        Assert.True(reply.Json.GetProperty("restarting").GetBoolean());
        await web.WebService.LastRestart.WaitAsync(RestartTimeout, TestContext.Current.CancellationToken);

        JsonElement restored = await SettingsCalls.GetAsync(web, "cache");
        Assert.Equal(12345, restored.GetProperty("maximumTtl").GetInt32());
    }

    [Fact]
    public async Task RestoringDhcp_PutsBackADeletedScope()
    {
        await using WebServiceHarness web = await WebServiceHarness.StartAsync();
        byte[] zip = await BackupCalls.TakeAsync(web, "dhcp");
        Assert.Contains("scopes/Default.scope", Zips.EntriesOf(zip));

        (await web.CallAsync("/api/dhcp/scopes/delete", await web.AdminTokenAsync(), ("name", "Default"))).EnsureOk();
        Assert.DoesNotContain("Default", await ScopeNamesAsync(web));

        (await BackupCalls.RestoreAsync(web, zip, "dhcp")).Expect(HttpStatusCode.OK);

        // The DHCP server loads each scope file on its own task.
        await DnsRequest.WaitUntilAsync(
            async () => (await ScopeNamesAsync(web)).Contains("Default"),
            "the restored scope to load"
        );
    }

    [Fact]
    public async Task RestoringApps_PutsBackAnUninstalledApp()
    {
        await using WebServiceHarness web = await WebServiceHarness.StartAsync();
        string admin = await web.AdminSessionAsync();
        MultipartFormDataContent install = new()
        {
            { new StringContent("Restored"), "name" },
            { new ByteArrayContent(Zips.RebindingApp()), "file", "app.zip" },
        };
        (await web.V1Async(HttpMethod.Post, "apps", install, admin)).Expect(HttpStatusCode.Created);
        byte[] zip = await BackupCalls.TakeAsync(web, "apps");

        (await web.V1Async(HttpMethod.Delete, "apps/Restored", session: admin)).Expect(HttpStatusCode.NoContent);

        (await BackupCalls.RestoreAsync(web, zip, "apps")).Expect(HttpStatusCode.OK);

        JsonElement apps = (await web.V1Async(HttpMethod.Get, "apps", session: admin)).Expect(HttpStatusCode.OK).Json;
        Assert.Contains(
            apps.GetProperty("items").EnumerateArray(),
            static app => app.GetProperty("name").GetString() == "Restored"
        );
    }

    /// <summary>
    /// The restored users don't know the caller, who made their account after the backup. The caller keeps their
    /// user and session and joins Administrators; a session the backup doesn't hold ends.
    /// </summary>
    [Fact]
    public async Task RestoringSignIn_KeepsTheCallersSession_AndEndsOthersTheBackupLacks()
    {
        await using WebServiceHarness web = await WebServiceHarness.StartAsync();
        string admin = await web.AdminSessionAsync();
        byte[] zip = await BackupCalls.TakeAsync(web, "signIn");

        string restorer = await web.CreateUserAsync("restorer");
        User holder = web.AuthManager.GetUser(restorer) ?? throw new InvalidOperationException("No user.");
        web.AuthManager.SetPermission(PermissionSection.Settings, holder, PermissionFlag.ViewModifyDelete);
        web.AuthManager.SetPermission(PermissionSection.Administration, holder, PermissionFlag.ViewModifyDelete);
        string caller = await web.ConsoleSignInAsync(restorer);
        string bystander = await web.ConsoleSignInAsync(await web.CreateUserAsync("bystander"));

        V1Reply reply = await BackupCalls.RestoreAsync(web, zip, "signIn", caller);

        reply.Expect(HttpStatusCode.OK);
        JsonElement me = (await web.V1Async(HttpMethod.Get, "me", session: caller)).Expect(HttpStatusCode.OK).Json;
        Assert.Contains("Administrators", Strings(me.GetProperty("groups")));
        (await web.V1Async(HttpMethod.Get, "me", session: bystander))
            .Expect(HttpStatusCode.Unauthorized, "unauthenticated");
        Assert.Null(web.AuthManager.GetUser("bystander"));
        (await web.V1Async(HttpMethod.Get, "me", session: admin)).Expect(HttpStatusCode.OK);
    }

    private static async Task<string[]> ScopeNamesAsync(WebServiceHarness web)
    {
        ApiReply list = (await web.CallAsync("/api/dhcp/scopes/list", await web.AdminTokenAsync())).EnsureOk();
        return [.. list.Response.GetProperty("scopes").EnumerateArray()
            .Select(static scope => scope.GetProperty("name").GetString() ?? "")];
    }

    private static string[] Strings(JsonElement array) =>
        [.. array.EnumerateArray().Select(static item => item.GetString() ?? "")];
}
