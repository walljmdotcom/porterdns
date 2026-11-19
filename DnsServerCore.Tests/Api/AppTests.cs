using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using DnsServerCore.Api;
using DnsServerCore.Auth;
using DnsServerCore.Tests.Auth;
using Xunit;

namespace DnsServerCore.Tests.Api;

/// <summary>
/// /api/v1/apps: installing from a checked zip, uninstalling, and editing an app's config with the app's own errors
/// shown. The app under test is DnsRebindingProtectionApp, built with the solution.
/// </summary>
public sealed class AppTests : IClassFixture<RunningWebService>
{
    private const string GoodConfig = """
        {
          "enableProtection": true,
          "bypassNetworks": [],
          "privateNetworks": ["10.0.0.0/8"],
          "privateDomains": ["home.arpa"]
        }
        """;

    private static readonly string[] AppFiles =
        ["DnsRebindingProtectionApp.dll", "DnsRebindingProtectionApp.deps.json", "TechnitiumLibrary.IO.dll"];

    private readonly WebServiceHarness _web;

    public AppTests(RunningWebService running)
    {
        _web = running.Harness;
    }

    [Fact]
    public async Task AnApp_InstallsListsTakesAConfigAndUninstalls()
    {
        string session = await _web.AdminSessionAsync();

        V1Reply installed = await _web.V1Async(HttpMethod.Post, "apps", Upload("Rebinding", AppZip()), session);
        installed.Expect(HttpStatusCode.Created);
        Assert.Equal("Rebinding", installed.Json.GetProperty("name").GetString());
        Assert.False(string.IsNullOrEmpty(installed.Json.GetProperty("version").GetString()));
        Assert.Equal(JsonValueKind.Array, installed.Json.GetProperty("recordClasses").ValueKind);

        JsonElement listed = Items(await _web.V1Async(HttpMethod.Get, "apps", session: session))
            .Single(static app => app.GetProperty("name").GetString() == "Rebinding");
        Assert.Equal(installed.Json.GetProperty("version").GetString(), listed.GetProperty("version").GetString());

        V1Reply config = await _web.V1Async(HttpMethod.Get, "apps/Rebinding/config", session: session);
        config.Expect(HttpStatusCode.OK);
        Assert.StartsWith("text/plain", config.ContentType, StringComparison.Ordinal);

        string edited = GoodConfig.Replace("home.arpa", "lan.example", StringComparison.Ordinal) + "\n// kept\n";
        (await PutConfigAsync("Rebinding", edited, session)).Expect(HttpStatusCode.NoContent);
        Assert.Equal(edited, await ConfigTextAsync("Rebinding", session));

        (await _web.V1Async(HttpMethod.Delete, "apps/Rebinding", session: session)).Expect(HttpStatusCode.NoContent);
        Assert.DoesNotContain(
            Items(await _web.V1Async(HttpMethod.Get, "apps", session: session)),
            static app => app.GetProperty("name").GetString() == "Rebinding"
        );
        Assert.False(Directory.Exists(Path.Combine(_web.WebService.ConfigFolder, "apps", "Rebinding")));

        (await _web.V1Async(HttpMethod.Delete, "apps/Rebinding", session: session))
            .Expect(HttpStatusCode.NotFound, "not-found");
    }

    [Theory]
    [InlineData("{ \"enableProtection\": true,, }", "line 1")]
    [InlineData("{\n  \"enableProtection\": tru\n}", "line 2")]
    [InlineData("[1, 2", "line 1")]
    public async Task ConfigThatIsntJson_IsRefusedWithWhere_AndTheOldConfigStays(string text, string where)
    {
        string session = await _web.AdminSessionAsync();
        string name = await InstallAsync("Json" + where.Length + text.Length, session);
        string before = await ConfigTextAsync(name, session);

        V1Reply reply = await PutConfigAsync(name, text, session);

        reply.Expect(HttpStatusCode.UnprocessableEntity, "validation-failed");
        Assert.Equal("The config isn't valid JSON.", reply.Json.GetProperty("title").GetString());
        string message = ConfigError(reply);
        Assert.StartsWith("Check " + where + ", position ", message, StringComparison.Ordinal);
        Assert.Equal(before, await ConfigTextAsync(name, session));
    }

    [Fact]
    public async Task ConfigTheAppRefuses_ShowsTheAppsMessage_AndTheAppKeepsItsSavedConfig()
    {
        string session = await _web.AdminSessionAsync();
        string name = await InstallAsync("Refused", session);
        string before = await ConfigTextAsync(name, session);
        string refused = GoodConfig.Replace("10.0.0.0/8", "not-a-network", StringComparison.Ordinal);

        V1Reply reply = await PutConfigAsync(name, refused, session);

        reply.Expect(HttpStatusCode.UnprocessableEntity, "validation-failed");
        Assert.Equal("The app refused this config.", reply.Json.GetProperty("title").GetString());
        Assert.False(string.IsNullOrWhiteSpace(ConfigError(reply)));
        Assert.DoesNotContain("   at ", reply.Json.GetRawText(), StringComparison.Ordinal);
        Assert.Equal(before, await ConfigTextAsync(name, session));

        (await PutConfigAsync(name, GoodConfig, session)).Expect(HttpStatusCode.NoContent);
        Assert.Equal(GoodConfig, await ConfigTextAsync(name, session));
    }

    [Fact]
    public async Task UpdatingAnApp_KeepsItsConfig()
    {
        string session = await _web.AdminSessionAsync();
        string name = await InstallAsync("Updated", session);
        string edited = GoodConfig.Replace("home.arpa", "kept.example", StringComparison.Ordinal);
        (await PutConfigAsync(name, edited, session)).Expect(HttpStatusCode.NoContent);

        MultipartFormDataContent body = new() { { new ByteArrayContent(AppZip()), "file", "app.zip" } };
        V1Reply updated = await _web.V1Async(HttpMethod.Put, "apps/" + name + "/package", body, session);

        updated.Expect(HttpStatusCode.OK);
        Assert.Equal(name, updated.Json.GetProperty("name").GetString());
        Assert.Equal(edited, await ConfigTextAsync(name, session));

        MultipartFormDataContent missing = new() { { new ByteArrayContent(AppZip()), "file", "app.zip" } };
        (await _web.V1Async(HttpMethod.Put, "apps/no-such-app/package", missing, session))
            .Expect(HttpStatusCode.NotFound, "not-found");
    }

    [Fact]
    public async Task InstallingANameTwice_IsAConflict()
    {
        string session = await _web.AdminSessionAsync();
        string name = await InstallAsync("Twice", session);

        V1Reply again = await _web.V1Async(HttpMethod.Post, "apps", Upload(name, AppZip()), session);

        again.Expect(HttpStatusCode.Conflict, "conflict");
    }

    [Theory]
    [InlineData("../evil.dll")]
    [InlineData("lib/../../evil.dll")]
    [InlineData("..\\evil.dll")]
    [InlineData("lib\\..\\..\\evil.dll")]
    [InlineData("/tmp/evil.dll")]
    [InlineData("\\tmp\\evil.dll")]
    [InlineData("C:/evil.dll")]
    [InlineData("..")]
    public async Task AZipWithAPathOutsideItsFolder_IsRefused_AndNothingIsWritten(string entry)
    {
        string session = await _web.AdminSessionAsync();
        string name = "Traversal" + entry.Length + entry.Count(static c => c == '\\');
        string configFolder = _web.WebService.ConfigFolder;
        string appsFolder = Path.Combine(configFolder, "apps");
        string[] before = Snapshot(appsFolder);

        V1Reply reply = await _web.V1Async(HttpMethod.Post, "apps", Upload(name, AppZip(extra: entry)), session);

        reply.Expect(HttpStatusCode.UnprocessableEntity, "validation-failed");
        Assert.Contains("outside", FieldError(reply, "file"), StringComparison.Ordinal);
        Assert.Equal(before, Snapshot(appsFolder));
        Assert.False(File.Exists(Path.Combine(configFolder, "evil.dll")));
        Assert.False(File.Exists(Path.Combine(Path.GetDirectoryName(configFolder) ?? configFolder, "evil.dll")));
        Assert.DoesNotContain(
            Items(await _web.V1Async(HttpMethod.Get, "apps", session: session)),
            app => app.GetProperty("name").GetString() == name
        );
    }

    [Theory]
    [InlineData("not a zip at all", "isn't a zip")]
    [InlineData("", "Choose")]
    public async Task AFileThatIsntAnAppZip_IsRefused(string content, string message)
    {
        string session = await _web.AdminSessionAsync();

        V1Reply reply = await _web.V1Async(
            HttpMethod.Post,
            "apps",
            Upload("NotAZip" + content.Length, Encoding.UTF8.GetBytes(content)),
            session
        );

        reply.Expect(HttpStatusCode.UnprocessableEntity, "validation-failed");
        Assert.Contains(message, FieldError(reply, "file"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AZipWithNoAssembly_IsRefused()
    {
        string session = await _web.AdminSessionAsync();
        byte[] zip = Zip(("README.md", "no code here"u8.ToArray()));

        V1Reply reply = await _web.V1Async(HttpMethod.Post, "apps", Upload("NoAssembly", zip), session);

        reply.Expect(HttpStatusCode.UnprocessableEntity, "validation-failed");
        Assert.Contains(".dll", FieldError(reply, "file"), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("a/b")]
    [InlineData("a\\b")]
    [InlineData("..")]
    [InlineData(".")]
    [InlineData("tab\there")]
    public async Task ABadName_IsRefused(string name)
    {
        string session = await _web.AdminSessionAsync();

        V1Reply reply = await _web.V1Async(HttpMethod.Post, "apps", Upload(name, AppZip()), session);

        reply.Expect(HttpStatusCode.UnprocessableEntity, "validation-failed");
        Assert.False(string.IsNullOrEmpty(FieldError(reply, "name")));
    }

    [Fact]
    public async Task AnInstallThatIsntMultipart_IsAnUnsupportedMediaType()
    {
        string session = await _web.AdminSessionAsync();

        V1Reply reply = await _web.V1Async(HttpMethod.Post, "apps", new { name = "Json" }, session);

        reply.Expect(HttpStatusCode.UnsupportedMediaType, "unsupported-media-type");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnUploadOverTheLimit_IsTooLarge(bool declaresLength)
    {
        string session = await _web.AdminSessionAsync();
        long size = AppPackageLimits.Default.MaxBytes + (1024 * 1024);
        StreamContent file = new(new ZeroStream(size, declaresLength));
        MultipartFormDataContent body = new() { { new StringContent("Huge"), "name" }, { file, "file", "app.zip" } };

        V1Reply reply = await _web.V1Async(HttpMethod.Post, "apps", body, session);

        reply.Expect(HttpStatusCode.RequestEntityTooLarge, "too-large");
        Assert.False(Directory.Exists(Path.Combine(_web.WebService.ConfigFolder, "apps", "Huge")));
    }

    [Fact]
    public async Task AConfigThatIsntText_OrIsTooLarge_IsRefused()
    {
        string session = await _web.AdminSessionAsync();
        string name = await InstallAsync("Limits", session);

        (await _web.V1Async(HttpMethod.Put, "apps/" + name + "/config", new { enableProtection = true }, session))
            .Expect(HttpStatusCode.UnsupportedMediaType, "unsupported-media-type");

        string huge = "{\"pad\": \"" + new string('x', AppEndpoints.MaxConfigBytes) + "\"}";
        (await PutConfigAsync(name, huge, session)).Expect(HttpStatusCode.RequestEntityTooLarge, "too-large");

        (await PutConfigAsync("no-such-app", GoodConfig, session)).Expect(HttpStatusCode.NotFound, "not-found");
        (await _web.V1Async(HttpMethod.Get, "apps/no-such-app/config", session: session))
            .Expect(HttpStatusCode.NotFound, "not-found");
    }

    [Fact]
    public async Task EachEndpoint_NeedsItsFlagOnApps()
    {
        string admin = await _web.AdminSessionAsync();
        string name = await InstallAsync("Guarded", admin);

        // Everyone holds apps: view, so a token without it stands in for a caller who lacks view.
        string user = await _web.CreateUserAsync("apps-modify");
        User holder = _web.AuthManager.GetUser(user) ?? throw new InvalidOperationException("No user.");
        string viewer = await _web.ConsoleSignInAsync(user);
        (_, string blind) = await _web.CreateApiTokenAsync(viewer, new { });

        AssertForbidden(await _web.V1WithTokenAsync(HttpMethod.Get, "apps", blind), "view");
        AssertForbidden(await _web.V1WithTokenAsync(HttpMethod.Get, "apps/" + name + "/config", blind), "view");

        (await _web.V1Async(HttpMethod.Get, "apps", session: viewer)).Expect(HttpStatusCode.OK);
        AssertForbidden(await PutConfigAsync(name, GoodConfig, viewer), "modify");

        _web.AuthManager.SetPermission(PermissionSection.Apps, holder, PermissionFlag.View | PermissionFlag.Modify);
        (await PutConfigAsync(name, GoodConfig, viewer)).Expect(HttpStatusCode.NoContent);
        AssertForbidden(await _web.V1Async(HttpMethod.Post, "apps", Upload("ByModify", AppZip()), viewer), "delete");
        AssertForbidden(
            await _web.V1Async(HttpMethod.Put, "apps/" + name + "/package", Upload(name, AppZip()), viewer),
            "delete"
        );
        AssertForbidden(await _web.V1Async(HttpMethod.Delete, "apps/" + name, session: viewer), "delete");

        (await _web.V1Async(HttpMethod.Get, "apps")).Expect(HttpStatusCode.Unauthorized, "unauthenticated");
    }

    [Fact]
    public void Check_RefusesTooManyEntries_AndTooManyBytesUnpacked()
    {
        byte[] three = Zip(("a.dll", new byte[10]), ("b.txt", new byte[10]), ("c.txt", new byte[10]));
        string? Check(long unpacked, int entries) =>
            AppPackage.Check(new MemoryStream(three), new AppPackageLimits(1024, unpacked, entries));

        Assert.Null(Check(1024, 3));
        Assert.Contains("more than 2 files", Check(1024, 2));
        Assert.Contains("unpacks", Check(29, 10));
        Assert.Null(Check(30, 10));
    }

    /// <summary>
    /// The unpacked-size limit sums the sizes the zip declares. That is safe only because .NET's reader stops an
    /// entry at its declared size, so an entry declaring 1 byte for 100,000 zeros yields 1 byte, here and when the
    /// engine extracts it. If a runtime change lets it yield more, the limit must count real bytes instead.
    /// </summary>
    [Fact]
    public void AnEntry_YieldsNoMoreThanItsDeclaredSize()
    {
        byte[] zip = Zip(("a.dll", new byte[100_000]));
        DeclareUncompressedSize(zip, 1);

        using ZipArchive archive = new(new MemoryStream(zip), ZipArchiveMode.Read);
        using Stream content = Assert.Single(archive.Entries).Open();
        long yielded = 0;
        byte[] buffer = new byte[8192];

        try
        {
            int read;
            while ((read = content.Read(buffer, 0, buffer.Length)) > 0)
                yielded += read;
        }
        catch (InvalidDataException)
        {
            // Refusing the mismatch outright is as good as stopping at the declared size.
        }

        Assert.True(yielded <= 1, "Inflated " + yielded + " bytes from an entry declaring 1.");
    }

    /// <summary>Overwrites the uncompressed size in every local header and central directory record.</summary>
    private static void DeclareUncompressedSize(byte[] zip, uint size)
    {
        for (int i = 0; i + 4 <= zip.Length; i++)
        {
            uint signature = BitConverter.ToUInt32(zip, i);
            int offset = signature switch
            {
                0x04034b50 => i + 22,
                0x02014b50 => i + 24,
                _ => -1,
            };

            if (offset > 0)
                BitConverter.TryWriteBytes(zip.AsSpan(offset, 4), size);
        }
    }

    [Theory]
    [InlineData("App.dll", true)]
    [InlineData("lib/net/App.dll", true)]
    [InlineData("./App.dll", true)]
    [InlineData("a..b/App.dll", true)]
    [InlineData("..App.dll", true)]
    [InlineData("../App.dll", false)]
    [InlineData("lib/../App.dll", false)]
    [InlineData("lib\\..\\App.dll", false)]
    [InlineData("/App.dll", false)]
    [InlineData("\\App.dll", false)]
    [InlineData("C:App.dll", false)]
    [InlineData("App\0.dll", false)]
    [InlineData("", false)]
    public void IsInsideFolder_FollowsEverySeparator(string path, bool inside)
    {
        Assert.Equal(inside, AppPackage.IsInsideFolder(path));
    }

    private async Task<string> InstallAsync(string name, string session)
    {
        V1Reply reply = await _web.V1Async(HttpMethod.Post, "apps", Upload(name, AppZip()), session);
        reply.Expect(HttpStatusCode.Created);
        return name;
    }

    private Task<V1Reply> PutConfigAsync(string name, string text, string session) =>
        _web.V1Async(
            HttpMethod.Put,
            "apps/" + Uri.EscapeDataString(name) + "/config",
            new StringContent(text, Encoding.UTF8, "text/plain"),
            session
        );

    private async Task<string> ConfigTextAsync(string name, string session)
    {
        using HttpClient http = new() { BaseAddress = _web.BaseAddress };
        using HttpRequestMessage request = new(HttpMethod.Get, "api/v1/apps/" + Uri.EscapeDataString(name) + "/config");
        request.Headers.Add("Cookie", WebServiceHarness.ConsoleCookie + "=" + session);
        using HttpResponseMessage response = await http.SendAsync(request, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
    }

    private static string[] Snapshot(string folder) =>
        [.. Directory.GetFileSystemEntries(folder, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal)];

    private static MultipartFormDataContent Upload(string name, byte[] zip) =>
        new() { { new StringContent(name), "name" }, { new ByteArrayContent(zip), "file", "app.zip" } };

    /// <summary>
    /// DnsRebindingProtectionApp's assembly and a config it accepts, plus an empty entry at <paramref name="extra"/>
    /// when given.
    /// </summary>
    private static byte[] AppZip(string? extra = null)
    {
        string output = typeof(AppTests).Assembly
            .GetCustomAttributes<AssemblyMetadataAttribute>()
            .Single(static attribute => attribute.Key == "DnsRebindingProtectionAppOutput")
            .Value ?? throw new InvalidOperationException("No path to the app's build output.");

        List<(string, byte[])> entries = [("dnsApp.config", Encoding.UTF8.GetBytes(GoodConfig))];
        foreach (string file in AppFiles)
            entries.Add((file, File.ReadAllBytes(Path.Combine(output, file))));

        if (extra is not null)
            entries.Add((extra, "planted"u8.ToArray()));

        return Zip([.. entries]);
    }

    private static byte[] Zip(params (string Name, byte[] Content)[] entries)
    {
        using MemoryStream stream = new();
        using (ZipArchive zip = new(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach ((string name, byte[] content) in entries)
            {
                using Stream entry = zip.CreateEntry(name).Open();
                entry.Write(content);
            }
        }

        return stream.ToArray();
    }

    private static JsonElement[] Items(V1Reply reply) =>
        [.. reply.Expect(HttpStatusCode.OK).Json.GetProperty("items").EnumerateArray()];

    private static string ConfigError(V1Reply reply) => FieldError(reply, "config");

    private static string FieldError(V1Reply reply, string field)
    {
        Assert.True(reply.Json.GetProperty("errors").TryGetProperty(field, out JsonElement messages), reply.ToString());
        return messages[0].GetString() ?? "";
    }

    private static void AssertForbidden(V1Reply reply, string flag)
    {
        reply.Expect(HttpStatusCode.Forbidden, "forbidden");
        JsonElement required = reply.Json.GetProperty("required");
        Assert.Equal("apps", required.GetProperty("section").GetString());
        Assert.Equal(flag, required.GetProperty("flag").GetString());
    }

    /// <summary>Zeros, as a stream that does or doesn't report its length, so a large upload costs no memory.</summary>
    private sealed class ZeroStream : Stream
    {
        private readonly long _length;
        private readonly bool _seekable;
        private long _position;

        public ZeroStream(long length, bool seekable)
        {
            _length = length;
            _seekable = seekable;
        }

        public override bool CanRead => true;

        public override bool CanSeek => _seekable;

        public override bool CanWrite => false;

        public override long Length => _seekable ? _length : throw new NotSupportedException();

        public override long Position
        {
            get => _position;
            set => _position = _seekable ? value : throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            int n = (int)Math.Min(count, _length - _position);
            Array.Clear(buffer, offset, n);
            _position += n;
            return n;
        }

        public override Task<int> ReadAsync(
            byte[] buffer,
            int offset,
            int count,
            CancellationToken cancellationToken
        ) => Task.FromResult(Read(buffer, offset, count));

        public override long Seek(long offset, SeekOrigin origin)
        {
            if (!_seekable)
                throw new NotSupportedException();

            _position = origin switch
            {
                SeekOrigin.Begin => offset,
                SeekOrigin.Current => _position + offset,
                _ => _length + offset,
            };
            return _position;
        }

        public override void Flush()
        {
        }

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
