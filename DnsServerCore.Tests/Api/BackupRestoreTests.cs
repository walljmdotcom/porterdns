using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using DnsServerCore.Data;
using DnsServerCore.Dns.ZoneManagers;
using DnsServerCore.Tests.Auth;
using Xunit;

namespace DnsServerCore.Tests.Api;

/// <summary>
/// A restore stages the backup's files, changes nothing the running server is using, and asks for a restart. The
/// start after it runs on the backup's copy, with what it replaced kept beside it. Each test has a server of its
/// own, and restarts it the way the host program does.
/// </summary>
public sealed class BackupRestoreTests
{
    private static readonly TimeSpan RestartTimeout = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task RestoringPorter_ChangesNothingUntilTheRestart_ThenPutsBackEverythingItHeld()
    {
        await using WebServiceHarness web = await WebServiceHarness.StartAsync();
        string folder = web.WebService.ConfigFolder;
        AuthZoneManager zones = web.DnsServer.AuthZoneManager;
        zones.CreatePrimaryZone("kept.test", false);
        await zones.SaveZoneAsync("kept.test");
        await SetMaximumTtlAsync(web, 12345);
        byte[] zip = await BackupCalls.TakeAsync(web, "porter");

        zones.DeleteZone("kept.test");
        await zones.SaveZoneAsync("kept.test");
        zones.CreatePrimaryZone("added.test", false);
        await zones.SaveZoneAsync("added.test");
        await SetMaximumTtlAsync(web, 54321);
        await web.CreateUserAsync("later");

        Task restartAsked = RestartAskedAsync(web);
        V1Reply reply = (await BackupCalls.RestoreAsync(web, zip, "porter")).Expect(HttpStatusCode.OK);

        Assert.Equal(["porter"], Strings(reply.Json.GetProperty("parts")));
        Assert.True(File.Exists(Path.Combine(folder, DatabaseBackup.StagedFolder, "porter.db")));
        Assert.NotNull(zones.GetAuthZoneInfo("added.test"));
        Assert.Equal(["added.test"], await Zones.ZoneStore.NamesAsync(folder));
        await restartAsked.WaitAsync(RestartTimeout, TestContext.Current.CancellationToken);

        await web.RestartAsync();

        Assert.NotNull(web.DnsServer.AuthZoneManager.GetAuthZoneInfo("kept.test"));
        Assert.Null(web.DnsServer.AuthZoneManager.GetAuthZoneInfo("added.test"));
        Assert.Null(web.AuthManager.GetUser("later"));
        JsonElement cache = await SettingsCalls.GetAsync(web, "cache");
        Assert.Equal(12345, cache.GetProperty("maximumTtl").GetInt32());

        // What the restore replaced is kept, and the staged copy is gone.
        Assert.False(Directory.Exists(Path.Combine(folder, DatabaseBackup.StagedFolder)));
        using ConfigFolder replaced = new();
        File.Copy(Path.Combine(folder, "porter.db" + DatabaseBackup.ReplacedSuffix), replaced.PathOf("porter.db"));
        Assert.Equal(["added.test"], await Zones.ZoneStore.NamesAsync(replaced.Path));
        Assert.False(File.Exists(Path.Combine(folder, "history.db" + DatabaseBackup.ReplacedSuffix)));
    }

    [Fact]
    public async Task RestoringHistory_ReplacesHistoryAlone()
    {
        await using WebServiceHarness web = await WebServiceHarness.StartAsync();
        string folder = web.WebService.ConfigFolder;
        byte[] zip = await BackupCalls.TakeAsync(web, "history");

        await AuthStore.RowsAsync(folder, "CREATE TABLE made_after_the_backup (x INTEGER)", DatabaseName.History);
        await web.CreateUserAsync("kept-user");

        (await BackupCalls.RestoreAsync(web, zip, "history")).Expect(HttpStatusCode.OK);
        await web.RestartAsync();

        List<object?[]> tables = await AuthStore.RowsAsync(
            folder,
            "SELECT name FROM sqlite_master WHERE name = 'made_after_the_backup'",
            DatabaseName.History
        );
        Assert.Empty(tables);
        Assert.NotNull(web.AuthManager.GetUser("kept-user"));
        Assert.True(File.Exists(Path.Combine(folder, "history.db" + DatabaseBackup.ReplacedSuffix)));
        Assert.False(File.Exists(Path.Combine(folder, "porter.db" + DatabaseBackup.ReplacedSuffix)));
    }

    [Fact]
    public async Task RestoringApps_PutsBackAnUninstalledApp_AndDropsALaterOne()
    {
        await using WebServiceHarness web = await WebServiceHarness.StartAsync();
        string admin = await web.AdminSessionAsync();
        (await InstallAsync(web, admin, "Restored")).Expect(HttpStatusCode.Created);
        byte[] zip = await BackupCalls.TakeAsync(web, "apps");
        Assert.Contains("apps/Restored/dnsApp.config", Zips.EntriesOf(zip));

        (await web.V1Async(HttpMethod.Delete, "apps/Restored", session: admin)).Expect(HttpStatusCode.NoContent);
        (await InstallAsync(web, admin, "Later")).Expect(HttpStatusCode.Created);

        (await BackupCalls.RestoreAsync(web, zip, "apps")).Expect(HttpStatusCode.OK);
        await web.RestartAsync();

        JsonElement apps = (await web.V1Async(HttpMethod.Get, "apps", session: await web.AdminSessionAsync()))
            .Expect(HttpStatusCode.OK).Json;
        string[] names = [.. apps.GetProperty("items").EnumerateArray()
            .Select(static app => app.GetProperty("name").GetString() ?? "")];
        Assert.Equal(["Restored"], names);
        string replaced = Path.Combine(web.WebService.ConfigFolder, "apps" + DatabaseBackup.ReplacedSuffix);
        Assert.True(Directory.Exists(replaced));
    }

    /// <summary>
    /// A second restore before the restart replaces the first, and a second restore after one keeps only the newest
    /// replaced copy.
    /// </summary>
    [Fact]
    public async Task ASecondRestore_ReplacesTheStagedOne_AndTheKeptCopy()
    {
        await using WebServiceHarness web = await WebServiceHarness.StartAsync();
        string folder = web.WebService.ConfigFolder;
        byte[] first = await BackupCalls.TakeAsync(web, "porter");
        await web.CreateUserAsync("second-user");
        byte[] second = await BackupCalls.TakeAsync(web, "porter");

        (await BackupCalls.RestoreAsync(web, first, "porter")).Expect(HttpStatusCode.OK);
        (await BackupCalls.RestoreAsync(web, second, "porter")).Expect(HttpStatusCode.OK);
        await web.RestartAsync();
        Assert.NotNull(web.AuthManager.GetUser("second-user"));

        (await BackupCalls.RestoreAsync(web, first, "porter")).Expect(HttpStatusCode.OK);
        await web.RestartAsync();
        Assert.Null(web.AuthManager.GetUser("second-user"));
        Assert.Single(Directory.GetFiles(folder, "porter.db" + DatabaseBackup.ReplacedSuffix + "*"));
    }

    /// <summary>
    /// A start that stopped between moving the live database away and moving the staged one in is finished by the
    /// next start, and a write-ahead log left by the old database isn't replayed into the new one.
    /// </summary>
    [Fact]
    public async Task AnInterruptedSwap_IsFinishedByTheNextStart()
    {
        using ConfigFolder folder = new();
        string staged = folder.PathOf(DatabaseBackup.StagedFolder);
        Directory.CreateDirectory(staged);
        await File.WriteAllTextAsync(Path.Combine(staged, "porter.db"), "new", TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(
            folder.PathOf("porter.db" + DatabaseBackup.ReplacedSuffix),
            "old",
            TestContext.Current.CancellationToken
        );
        await File.WriteAllTextAsync(folder.PathOf("porter.db-wal"), "stale", TestContext.Current.CancellationToken);

        List<string> applied = DatabaseBackup.ApplyStaged(folder.Path);

        Assert.Equal(["porter.db"], applied);
        Assert.Equal(
            "new",
            await File.ReadAllTextAsync(folder.PathOf("porter.db"), TestContext.Current.CancellationToken)
        );
        Assert.False(File.Exists(folder.PathOf("porter.db-wal")));
        Assert.Equal(
            "old",
            await File.ReadAllTextAsync(
                folder.PathOf("porter.db" + DatabaseBackup.ReplacedSuffix),
                TestContext.Current.CancellationToken
            )
        );
        Assert.False(Directory.Exists(staged));
        Assert.Empty(DatabaseBackup.ApplyStaged(folder.Path));
    }

    private static Task RestartAskedAsync(WebServiceHarness web)
    {
        TaskCompletionSource asked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        web.WebService.RestartRequested += () => asked.TrySetResult();
        return asked.Task;
    }

    private static async Task SetMaximumTtlAsync(WebServiceHarness web, int seconds)
    {
        Dictionary<string, object?> cache = SettingsCalls.Editable(await SettingsCalls.GetAsync(web, "cache"));
        cache["maximumTtl"] = seconds;
        (await SettingsCalls.PutAsync(web, "cache", cache)).Expect(HttpStatusCode.OK);
    }

    private static Task<V1Reply> InstallAsync(WebServiceHarness web, string session, string name)
    {
        MultipartFormDataContent install = new()
        {
            { new StringContent(name), "name" },
            { new ByteArrayContent(Zips.RebindingApp()), "file", "app.zip" },
        };
        return web.V1Async(HttpMethod.Post, "apps", install, session);
    }

    private static string[] Strings(JsonElement array) =>
        [.. array.EnumerateArray().Select(static item => item.GetString() ?? "")];
}
