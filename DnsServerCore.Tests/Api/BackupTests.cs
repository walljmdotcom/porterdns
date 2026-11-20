using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using DnsServerCore.Api;
using DnsServerCore.Auth;
using DnsServerCore.Tests.Auth;
using Xunit;

namespace DnsServerCore.Tests.Api;

/// <summary>
/// /api/v1/backup: what each part's zip holds, who may download or restore each part, and the uploads a restore
/// refuses before it changes anything. Restores that change the server are in <see cref="BackupRestoreTests"/>.
/// </summary>
public sealed class BackupTests : IClassFixture<RunningWebService>
{
    private const string Zone = "backup-content.test";

    private readonly WebServiceHarness _web;

    public BackupTests(RunningWebService running)
    {
        _web = running.Harness;

        if (_web.DnsServer.AuthZoneManager.GetAuthZoneInfo(Zone) is null)
            _web.DnsServer.AuthZoneManager.CreatePrimaryZone(Zone, false);
    }

    /// <summary>Each part, a file every backup of it holds, and the test every entry in it passes.</summary>
    public static readonly TheoryData<string, string[], string> Parts = new()
    {
        { "settings", ["dns.config", "webservice.config"], "config files" },
        { "zones", ["zones/" + Zone + ".zone"], "zones/" },
        { "dhcp", ["scopes/Default.scope"], "scopes/" },
        { "apps", [], "apps/" },
        { "signIn", ["auth.config", "signin.config"], "auth" },
    };

    [Theory]
    [MemberData(nameof(Parts))]
    public async Task EachPart_HoldsItsFiles_AndNoOthers(string part, string[] required, string kind)
    {
        BackupDownload download = await BackupCalls.DownloadAsync(_web, part);

        Assert.Equal(HttpStatusCode.OK, download.Status);
        Assert.Equal("application/zip", download.ContentType);
        Assert.EndsWith("_backup.zip", download.FileName, StringComparison.Ordinal);
        string[] entries = download.Entries;
        Assert.All(required, file => Assert.Contains(file, entries));
        Assert.All(entries, entry => Assert.True(BelongsTo(kind, entry), part + " holds " + entry));
    }

    [Fact]
    public async Task SeveralParts_AreOneZip()
    {
        string[] entries = (await BackupCalls.DownloadAsync(_web, "settings, zones,signIn")).Entries;

        Assert.Contains("dns.config", entries);
        Assert.Contains("zones/" + Zone + ".zone", entries);
        Assert.Contains("auth.config", entries);
        Assert.DoesNotContain(entries, static entry => entry.StartsWith("scopes/", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("", "Pick at least one part.")]
    [InlineData("blocking", "isn't in backups yet")]
    [InlineData("queryHistory", "isn't in backups yet")]
    [InlineData("zones,nope", "isn't a part")]
    public async Task BadParts_AreRefused(string parts, string message)
    {
        BackupDownload download = await BackupCalls.DownloadAsync(_web, parts);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, download.Status);
        using (JsonDocument problem = JsonDocument.Parse(download.Body))
        {
            string? first = problem.RootElement.GetProperty("errors").GetProperty("parts")[0].GetString();
            Assert.Contains(message, first, StringComparison.Ordinal);
        }

        V1Reply restore = await BackupCalls.RestoreAsync(_web, Zips.Of(("dns.config", "DC"u8.ToArray())), parts);
        Assert.Contains(message, BackupCalls.FieldErrors(restore, "parts")[0], StringComparison.Ordinal);
    }

    [Fact]
    public async Task EveryCall_NeedsDeleteOnSettings()
    {
        string admin = await _web.AdminSessionAsync();
        (_, string modifier) = await _web.CreateApiTokenAsync(
            admin,
            new { settings = WebServiceHarness.Flags(view: true, modify: true) }
        );

        BackupDownload download = await BackupCalls.DownloadAsync(_web, "settings", token: modifier);
        Assert.Equal(HttpStatusCode.Forbidden, download.Status);
        AssertRequired(download.Body, "settings", "delete");

        V1Reply inspect = await _web.V1WithTokenAsync(
            HttpMethod.Post,
            "backup/inspect",
            modifier,
            BackupCalls.Upload(Zips.Of(("dns.config", "DC"u8.ToArray())), null)
        );
        inspect.Expect(HttpStatusCode.Forbidden, "forbidden");

        (await _web.V1Async(HttpMethod.Get, "backup?parts=settings"))
            .Expect(HttpStatusCode.Unauthorized, "unauthenticated");
    }

    /// <summary>
    /// A part that another section owns needs that section's flag on top of settings: delete. A caller with
    /// settings: delete alone is refused, naming the section and flag; with the flag added, the call gets past the
    /// check. The restore uses a file without the part, so it ends in a 422 and changes nothing.
    /// </summary>
    [Theory]
    [InlineData("zones", "zones", "view", "delete")]
    [InlineData("dhcp", "dhcp", "view", "delete")]
    [InlineData("apps", "apps", "view", "delete")]
    [InlineData("signIn", "administration", "delete", "delete")]
    public async Task AnOwnedPart_NeedsItsSectionsFlag(string part, string section, string download, string restore)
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
        byte[] other = Zips.Of(("log.config", "LS"u8.ToArray()));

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
    }

    [Fact]
    public async Task RestoringSignIn_NeedsAConsoleSession()
    {
        (_, string token) = await _web.CreateApiTokenAsync(
            await _web.AdminSessionAsync(),
            new
            {
                settings = WebServiceHarness.Flags(view: true, modify: true, delete: true),
                administration = WebServiceHarness.Flags(view: true, modify: true, delete: true),
            },
            "sign-in restorer"
        );
        byte[] zip = Zips.Of(("auth.config", "AS"u8.ToArray()));

        V1Reply reply = await _web.V1WithTokenAsync(
            HttpMethod.Post,
            "backup/restore",
            token,
            BackupCalls.Upload(zip, "signIn")
        );

        reply.Expect(HttpStatusCode.Forbidden, "forbidden");
        Assert.Equal(JsonValueKind.Null, reply.Json.GetProperty("required").ValueKind);
    }

    [Theory]
    [InlineData("../evil.config")]
    [InlineData("zones/../../evil.zone")]
    [InlineData("zones\\..\\..\\evil.zone")]
    [InlineData("/tmp/evil.zone")]
    [InlineData("C:/evil.zone")]
    public async Task AZipWithAPathOutsideTheConfigFolder_IsRefused_AndNothingIsWritten(string entry)
    {
        string folder = _web.WebService.ConfigFolder;
        string parent = Path.GetDirectoryName(folder) ?? folder;
        byte[] zip = Zips.Of(("zones/kept.zone", "zone"u8.ToArray()), (entry, "planted"u8.ToArray()));

        V1Reply reply = await BackupCalls.RestoreAsync(_web, zip, "zones");

        Assert.Contains("outside", BackupCalls.FieldErrors(reply, "file")[0], StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(parent, "evil.zone")));
        Assert.False(File.Exists(Path.Combine(parent, "evil.config")));
        Assert.False(File.Exists(Path.Combine(folder, "zones", "kept.zone")));
        Assert.NotNull(_web.DnsServer.AuthZoneManager.GetAuthZoneInfo(Zone));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnUploadOverTheLimit_IsTooLarge(bool declaresLength)
    {
        long size = ZipUploadLimits.Default.MaxBytes + (1024 * 1024);
        HttpContent file = new StreamContent(new ZeroStream(size, declaresLength));

        V1Reply reply = await _web.V1Async(
            HttpMethod.Post,
            "backup/restore",
            BackupCalls.Upload(file, "zones"),
            await _web.AdminSessionAsync()
        );

        reply.Expect(HttpStatusCode.RequestEntityTooLarge, "too-large");
    }

    [Fact]
    public async Task ARestoreThatIsntMultipart_IsAnUnsupportedMediaType()
    {
        V1Reply reply = await _web.V1Async(
            HttpMethod.Post,
            "backup/restore",
            new { parts = "zones" },
            await _web.AdminSessionAsync()
        );

        reply.Expect(HttpStatusCode.UnsupportedMediaType, "unsupported-media-type");
    }

    public static readonly TheoryData<string, byte[], string, string> Refusals = new()
    {
        { "file", Encoding.UTF8.GetBytes("not a zip"), "zones", "isn't a zip" },
        { "file", Zips.Of(("README.md", "hello"u8.ToArray())), "zones", "isn't a Porter backup" },
        { "file", Zips.Of(("dns.config", "XX not a config"u8.ToArray())), "settings", "isn't a file Porter wrote" },
        { "file", Zips.Of(("scopes/x.scope", "XX"u8.ToArray())), "dhcp", "isn't a file Porter wrote" },
        { "parts", Zips.Of(("zones/a.zone", "zone"u8.ToArray())), "settings,zones", "holds no settings" },
    };

    [Theory]
    [MemberData(nameof(Refusals))]
    public async Task ABackupThatDoesntFit_IsRefused_BeforeAnythingChanges(
        string field,
        byte[] zip,
        string parts,
        string message
    )
    {
        V1Reply reply = await BackupCalls.RestoreAsync(_web, zip, parts);

        Assert.Contains(message, BackupCalls.FieldErrors(reply, field)[0], StringComparison.Ordinal);
        Assert.NotNull(_web.DnsServer.AuthZoneManager.GetAuthZoneInfo(Zone));
    }

    [Fact]
    public async Task Inspect_ListsThePartsAFileHolds()
    {
        byte[] zip = await BackupCalls.TakeAsync(_web, "signIn,zones,settings");

        V1Reply reply = await _web.V1Async(
            HttpMethod.Post,
            "backup/inspect",
            BackupCalls.Upload(zip, null),
            await _web.AdminSessionAsync()
        );

        reply.Expect(HttpStatusCode.OK);
        Assert.Equal(
            ["settings", "zones", "signIn"],
            reply.Json.GetProperty("parts").EnumerateArray().Select(static part => part.GetString())
        );
    }

    private static bool BelongsTo(string kind, string entry) =>
        kind switch
        {
            "config files" => entry is "dns.config" or "webservice.config" or "log.config"
                || entry.EndsWith(".pfx", StringComparison.Ordinal)
                || entry.EndsWith(".p12", StringComparison.Ordinal),
            "auth" => entry is "auth.config" or "signin.config",
            _ => entry.StartsWith(kind, StringComparison.Ordinal),
        };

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
