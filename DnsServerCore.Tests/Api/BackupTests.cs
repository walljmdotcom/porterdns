using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using DnsServerCore.Api;
using DnsServerCore.Auth;
using DnsServerCore.Data;
using DnsServerCore.Tests.Auth;
using DnsServerCore.Tests.Fixtures;
using Xunit;

namespace DnsServerCore.Tests.Api;

/// <summary>
/// /api/v1/backup: what each part's zip holds, who may download or restore each part, and the uploads a restore
/// refuses before it stages anything. Restores that go through are in <see cref="BackupRestoreTests"/>.
/// </summary>
public sealed class BackupTests : IClassFixture<RunningWebService>
{
    private readonly WebServiceHarness _web;

    public BackupTests(RunningWebService running)
    {
        _web = running.Harness;
    }

    [Theory]
    [InlineData("porter", "porter.db")]
    [InlineData("history", "history.db")]
    [InlineData("porter, history", "porter.db,history.db")]
    public async Task EachPart_IsItsDatabase_AndNoOther(string parts, string files)
    {
        BackupDownload download = await BackupCalls.DownloadAsync(_web, parts);

        Assert.Equal(HttpStatusCode.OK, download.Status);
        Assert.Equal("application/zip", download.ContentType);
        Assert.EndsWith("_backup.zip", download.FileName, StringComparison.Ordinal);
        Assert.Equal(files.Split(',').Order(StringComparer.Ordinal), download.Entries);
    }

    [Fact]
    public async Task TheAppsPart_HoldsOnlyTheAppsFolder()
    {
        string[] entries = (await BackupCalls.DownloadAsync(_web, "apps")).Entries;

        Assert.All(entries, static entry => Assert.StartsWith("apps/", entry, StringComparison.Ordinal));
    }

    /// <summary>
    /// The copy is a whole database a server could start on, taken while this one runs, with a zone made a moment
    /// ago and not yet saved by its timer in it. No copy is left in the config folder.
    /// </summary>
    [Fact]
    public async Task ThePorterCopy_HoldsWhatTheServerHolds_IncludingChangesNotYetSaved()
    {
        const string zone = "backup-content.test";
        if (_web.DnsServer.AuthZoneManager.GetAuthZoneInfo(zone) is null)
        {
            _web.DnsServer.AuthZoneManager.CreatePrimaryZone(zone, false);
            _web.DnsServer.AuthZoneManager.SaveZoneSoon(zone);
        }

        byte[] zip = await BackupCalls.TakeAsync(_web, "porter");

        using ConfigFolder copy = new();
        await File.WriteAllBytesAsync(
            copy.PathOf("porter.db"),
            EntryOf(zip, "porter.db"),
            TestContext.Current.CancellationToken
        );
        List<object?[]> zones = await AuthStore.RowsAsync(copy.Path, "SELECT name FROM zones");
        Assert.Contains(zones, static row => (string?)row[0] == zone);
        List<object?[]> check = await AuthStore.RowsAsync(copy.Path, "PRAGMA integrity_check");
        Assert.Equal("ok", check[0][0]);

        Assert.Empty(Directory.GetFiles(_web.WebService.ConfigFolder, "backup-copy-*"));
    }

    [Theory]
    [InlineData("", "Pick at least one part.")]
    [InlineData("porter,nope", "isn't a part")]
    [InlineData("zones", "isn't a part")]
    [InlineData("signIn", "isn't a part")]
    public async Task BadParts_AreRefused(string parts, string message)
    {
        BackupDownload download = await BackupCalls.DownloadAsync(_web, parts);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, download.Status);
        using (JsonDocument problem = JsonDocument.Parse(download.Body))
        {
            string? first = problem.RootElement.GetProperty("errors").GetProperty("parts")[0].GetString();
            Assert.Contains(message, first, StringComparison.Ordinal);
        }

        V1Reply restore = await BackupCalls.RestoreAsync(_web, Zips.Of(("porter.db", "x"u8.ToArray())), parts);
        Assert.Contains(message, BackupCalls.FieldErrors(restore, "parts")[0], StringComparison.Ordinal);
    }

    [Fact]
    public async Task EveryCall_NeedsDeleteOnSettings()
    {
        string admin = await _web.AdminSessionAsync();
        (_, string modifier) = await _web.CreateApiTokenAsync(
            admin,
            new
            {
                settings = WebServiceHarness.Flags(view: true, modify: true),
                administration = WebServiceHarness.Flags(view: true, modify: true, delete: true),
            }
        );

        BackupDownload download = await BackupCalls.DownloadAsync(_web, "porter", token: modifier);
        Assert.Equal(HttpStatusCode.Forbidden, download.Status);
        AssertRequired(download.Body, "settings", "delete");

        V1Reply inspect = await _web.V1WithTokenAsync(
            HttpMethod.Post,
            "backup/inspect",
            modifier,
            BackupCalls.Upload(Zips.Of(("porter.db", "x"u8.ToArray())), null)
        );
        inspect.Expect(HttpStatusCode.Forbidden, "forbidden");

        (await _web.V1Async(HttpMethod.Get, "backup?parts=porter"))
            .Expect(HttpStatusCode.Unauthorized, "unauthenticated");
    }

    /// <summary>
    /// Each part needs its own section's flag on top of settings: delete. porter.db, which holds password hashes,
    /// sessions, and keys, needs administration: delete even to download. A caller with settings: delete alone is
    /// refused, naming the section and flag; with the flag added, the call gets past the check. The restore uses a
    /// file without the part, so it ends in a 422 and stages nothing.
    /// </summary>
    [Theory]
    [InlineData("porter", "administration", "delete", "delete")]
    [InlineData("history", "logs", "view", "delete")]
    [InlineData("apps", "apps", "view", "delete")]
    public async Task APart_NeedsItsSectionsFlag(string part, string section, string download, string restore)
    {
        string user = await _web.CreateUserAsync("backup-" + part);
        User holder = _web.AuthManager.GetUser(user) ?? throw new InvalidOperationException("No user.");
        _web.AuthManager.SetPermission(PermissionSection.Settings, holder, PermissionFlag.ViewModifyDelete);
        ApiSections.TryParse(section, out PermissionSection owner);

        // Everyone holds view on some sections, so a token stands in for a caller with settings alone.
        string session = await _web.ConsoleSignInAsync(user);
        (_, string settingsOnly) = await _web.CreateApiTokenAsync(
            await _web.AdminSessionAsync(),
            new { settings = WebServiceHarness.Flags(view: true, modify: true, delete: true) },
            "settings only " + part
        );
        byte[] other = part == "apps"
            ? Zips.Of(("history.db", "x"u8.ToArray()))
            : Zips.Of(("apps/Example/dnsApp.config", "x"u8.ToArray()));

        BackupDownload refused = await BackupCalls.DownloadAsync(_web, part, token: settingsOnly);
        Assert.Equal(HttpStatusCode.Forbidden, refused.Status);
        AssertRequired(refused.Body, section, download);

        V1Reply refusedRestore = await _web.V1WithTokenAsync(
            HttpMethod.Post,
            "backup/restore",
            settingsOnly,
            BackupCalls.Upload(other, part)
        );
        refusedRestore.Expect(HttpStatusCode.Forbidden, "forbidden");
        AssertRequired(refusedRestore.Json, section, restore);

        _web.AuthManager.SetPermission(owner, holder, ApiSections.ToFlags(Flags(download)));
        Assert.Equal(HttpStatusCode.OK, (await BackupCalls.DownloadAsync(_web, part, session)).Status);

        if (download != restore)
        {
            V1Reply viewOnly = await BackupCalls.RestoreAsync(_web, other, part, session);
            viewOnly.Expect(HttpStatusCode.Forbidden, "forbidden");
            AssertRequired(viewOnly.Json, section, restore);
        }

        _web.AuthManager.SetPermission(owner, holder, PermissionFlag.ViewModifyDelete);
        V1Reply allowed = await BackupCalls.RestoreAsync(_web, other, part, session);
        Assert.Contains("holds no", BackupCalls.FieldErrors(allowed, "parts")[0], StringComparison.Ordinal);
        AssertNothingStaged();
    }

    /// <summary>Restoring porter.db replaces every user and session, which a token can't do.</summary>
    [Fact]
    public async Task RestoringPorter_NeedsAConsoleSession()
    {
        (_, string token) = await _web.CreateApiTokenAsync(
            await _web.AdminSessionAsync(),
            new
            {
                settings = WebServiceHarness.Flags(view: true, modify: true, delete: true),
                administration = WebServiceHarness.Flags(view: true, modify: true, delete: true),
            },
            "porter restorer"
        );
        byte[] zip = await BackupCalls.TakeAsync(_web, "porter");

        V1Reply reply = await _web.V1WithTokenAsync(
            HttpMethod.Post,
            "backup/restore",
            token,
            BackupCalls.Upload(zip, "porter")
        );

        reply.Expect(HttpStatusCode.Forbidden, "forbidden");
        Assert.Equal(JsonValueKind.Null, reply.Json.GetProperty("required").ValueKind);
        AssertNothingStaged();
    }

    [Theory]
    [InlineData("../evil.config")]
    [InlineData("apps/../../evil.dll")]
    [InlineData("apps\\..\\..\\evil.dll")]
    [InlineData("/tmp/evil.dll")]
    [InlineData("C:/evil.dll")]
    public async Task AZipWithAPathOutsideTheConfigFolder_IsRefused_AndNothingIsWritten(string entry)
    {
        string folder = _web.WebService.ConfigFolder;
        string parent = Path.GetDirectoryName(folder) ?? folder;
        byte[] zip = Zips.Of(("apps/Kept/dnsApp.config", "kept"u8.ToArray()), (entry, "planted"u8.ToArray()));

        V1Reply reply = await BackupCalls.RestoreAsync(_web, zip, "apps");

        Assert.Contains("outside", BackupCalls.FieldErrors(reply, "file")[0], StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(parent, "evil.dll")));
        Assert.False(File.Exists(Path.Combine(parent, "evil.config")));
        Assert.False(Directory.Exists(Path.Combine(folder, "apps", "Kept")));
        AssertNothingStaged();
    }

    [Fact]
    public async Task ARestoreThatIsntMultipart_IsAnUnsupportedMediaType()
    {
        V1Reply reply = await _web.V1Async(
            HttpMethod.Post,
            "backup/restore",
            new { parts = "porter" },
            await _web.AdminSessionAsync()
        );

        reply.Expect(HttpStatusCode.UnsupportedMediaType, "unsupported-media-type");
    }

    public static readonly TheoryData<string, byte[], string, string> Refusals = new()
    {
        { "file", Encoding.UTF8.GetBytes("not a zip"), "porter", "isn't a zip" },
        { "file", Zips.Of(("README.md", "hello"u8.ToArray())), "porter", "isn't a Porter backup" },
        { "file", Zips.Of(("dns.config", "DC"u8.ToArray())), "porter", "isn't a Porter backup" },
        { "file", Zips.Of(("porter.db", new byte[2048])), "porter", "isn't a database Porter wrote" },
        { "file", Zips.Of(("porter.db", "garbage, not SQLite"u8.ToArray())), "porter", "Porter wrote" },
        { "file", Zips.Of(("history.db", Array.Empty<byte>())), "history", "isn't a history.db Porter wrote" },
        { "parts", Zips.Of(("history.db", "x"u8.ToArray())), "porter,history", "holds no porter" },
    };

    [Theory]
    [MemberData(nameof(Refusals))]
    public async Task ABackupThatDoesntFit_IsRefused_AndNothingIsStaged(
        string field,
        byte[] zip,
        string parts,
        string message
    )
    {
        V1Reply reply = await BackupCalls.RestoreAsync(_web, zip, parts);

        Assert.Contains(message, BackupCalls.FieldErrors(reply, field)[0], StringComparison.Ordinal);
        AssertNothingStaged();
    }

    /// <summary>A real database of the wrong kind, or one with a migration this build doesn't know, is refused.
    /// </summary>
    [Fact]
    public async Task TheWrongDatabase_OrOneFromANewerPorter_IsRefused()
    {
        byte[] zip = await BackupCalls.TakeAsync(_web, "porter,history");

        byte[] swapped = Zips.Of(("porter.db", EntryOf(zip, "history.db")));
        V1Reply wrong = await BackupCalls.RestoreAsync(_web, swapped, "porter");
        Assert.Contains("isn't a porter.db", BackupCalls.FieldErrors(wrong, "file")[0], StringComparison.Ordinal);

        using ConfigFolder edit = new();
        await File.WriteAllBytesAsync(
            edit.PathOf("porter.db"),
            EntryOf(zip, "porter.db"),
            TestContext.Current.CancellationToken
        );
        await AuthStore.ExecuteAsync(
            edit.Path,
            "INSERT INTO schemaversions (scriptname, applied) VALUES ('9999_FromTheFuture.sql', 0)"
        );
        byte[] newer = Zips.Of(
            ("porter.db", await File.ReadAllBytesAsync(edit.PathOf("porter.db"), TestContext.Current.CancellationToken))
        );

        V1Reply refused = await BackupCalls.RestoreAsync(_web, newer, "porter");
        Assert.Contains("newer Porter", BackupCalls.FieldErrors(refused, "file")[0], StringComparison.Ordinal);
        AssertNothingStaged();
    }

    [Fact]
    public async Task Inspect_ListsThePartsAFileHolds()
    {
        byte[] zip = await BackupCalls.TakeAsync(_web, "history,porter");

        V1Reply reply = await _web.V1Async(
            HttpMethod.Post,
            "backup/inspect",
            BackupCalls.Upload(zip, null),
            await _web.AdminSessionAsync()
        );

        reply.Expect(HttpStatusCode.OK);
        Assert.Equal(
            ["porter", "history"],
            reply.Json.GetProperty("parts").EnumerateArray().Select(static part => part.GetString())
        );
    }

    internal static byte[] EntryOf(byte[] zip, string name)
    {
        using ZipArchive archive = new(new MemoryStream(zip), ZipArchiveMode.Read);
        ZipArchiveEntry entry = archive.GetEntry(name) ?? throw new InvalidOperationException("No " + name + ".");
        using Stream source = entry.Open();
        using MemoryStream content = new();
        source.CopyTo(content);
        return content.ToArray();
    }

    private void AssertNothingStaged()
    {
        string folder = _web.WebService.ConfigFolder;
        Assert.False(Directory.Exists(Path.Combine(folder, DatabaseBackup.StagedFolder)));
        Assert.False(Directory.Exists(Path.Combine(folder, "restore-incoming")));
    }

    private static SectionFlags Flags(string flag) =>
        flag == "view" ? new SectionFlags(true, false, false) : new SectionFlags(true, true, true);

    private static void AssertRequired(byte[] problem, string section, string flag)
    {
        using JsonDocument document = JsonDocument.Parse(problem);
        AssertRequired(document.RootElement, section, flag);
    }

    private static void AssertRequired(JsonElement problem, string section, string flag)
    {
        Assert.Equal("forbidden", problem.GetProperty("code").GetString());
        JsonElement required = problem.GetProperty("required");
        Assert.Equal(section, required.GetProperty("section").GetString());
        Assert.Equal(flag, required.GetProperty("flag").GetString());
    }
}
