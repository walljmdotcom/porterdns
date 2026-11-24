using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using DnsServerCore.Tests.Auth;
using Xunit;

namespace DnsServerCore.Tests.Api;

/// <summary>
/// The console at the root: its files, the index page every client-side route gets, the 404 for a missing asset,
/// its security headers, the redirect from its former home at /console/, and the API and SSO paths it leaves alone.
/// </summary>
public sealed partial class ConsoleFilesTests : IClassFixture<RunningWebService>
{
    private static readonly string ConsoleFolder = Path.Combine(AppContext.BaseDirectory, "console");

    private readonly WebServiceHarness _web;

    public ConsoleFilesTests(RunningWebService running)
    {
        _web = running.Harness;
    }

    [Theory]
    [InlineData("")]
    [InlineData("login")]
    [InlineData("login?return=%2Fzones")]
    [InlineData("zones")]
    [InlineData("zones/")]
    [InlineData("zones/core.home")]
    [InlineData("zones/1.168.192.in-addr.arpa/records")]
    [InlineData("system/tokens?q=a&q=b")]
    [InlineData("no-such-page")]
    [InlineData("index.html")]
    [InlineData("ZONES")]
    [InlineData("apis")]
    [InlineData("ssology")]
    [InlineData("consoles/")]
    [InlineData("zones/api")]
    public async Task ClientRoutes_GetTheIndexPage(string path)
    {
        PageReply reply = await _web.PageAsync(HttpMethod.Get, path);

        Assert.True(reply.Status == HttpStatusCode.OK, reply.ToString());
        Assert.Equal("text/html; charset=utf-8", reply.Header("Content-Type"));
        Assert.Equal(await ReadConsoleFileAsync("index.html"), reply.Body);
        AssertConsoleHeaders(reply);
    }

    [Fact]
    public async Task Head_OnARoute_SendsTheIndexLengthWithoutABody()
    {
        PageReply reply = await _web.PageAsync(HttpMethod.Head, "zones");

        Assert.Equal(HttpStatusCode.OK, reply.Status);
        long length = new FileInfo(Path.Combine(ConsoleFolder, "index.html")).Length;
        Assert.Equal(length.ToString(CultureInfo.InvariantCulture), reply.Header("Content-Length"));
        Assert.Empty(reply.Body);
        AssertConsoleHeaders(reply);
    }

    [Theory]
    [InlineData("assets/main.js", "text/javascript")]
    [InlineData("assets/console.css", "text/css")]
    [InlineData("assets/favicon.svg", "image/svg+xml")]
    public async Task Assets_AreServedAsTheyAre(string file, string mediaType)
    {
        PageReply reply = await _web.PageAsync(HttpMethod.Get, file);

        Assert.True(reply.Status == HttpStatusCode.OK, reply.ToString());
        Assert.Equal(mediaType, reply.Header("Content-Type"));
        Assert.Equal(await ReadConsoleFileAsync(file), reply.Body);
        Assert.NotNull(reply.Header("ETag"));
        AssertConsoleHeaders(reply);
    }

    [Theory]
    [InlineData("assets/missing.js")]
    [InlineData("assets/MISSING.css")]
    [InlineData("assets/nested/missing.js")]
    [InlineData("assets/index.html")]
    [InlineData("assets/")]
    [InlineData("assets")]
    [InlineData("assets/zones")]
    public async Task MissingAssets_Are404_NotTheIndexPage(string path)
    {
        PageReply reply = await _web.PageAsync(HttpMethod.Get, path);

        Assert.True(reply.Status == HttpStatusCode.NotFound, reply.ToString());
        Assert.Empty(reply.Body);
        AssertConsoleHeaders(reply);
    }

    [Theory]
    [InlineData("POST", "")]
    [InlineData("PUT", "zones")]
    [InlineData("DELETE", "login")]
    [InlineData("POST", "assets/main.js")]
    public async Task OtherMethods_Are404(string method, string path)
    {
        PageReply reply = await _web.PageAsync(new HttpMethod(method), path);

        Assert.True(reply.Status == HttpStatusCode.NotFound, reply.ToString());
        Assert.Empty(reply.Body);
    }

    [Theory]
    [InlineData("console", "/")]
    [InlineData("console/", "/")]
    [InlineData("console?return=x", "/?return=x")]
    [InlineData("console/zones/core.home", "/zones/core.home")]
    [InlineData("CONSOLE/zones", "/zones")]
    [InlineData("console/system/tokens?q=a&q=b", "/system/tokens?q=a&q=b")]
    [InlineData("console/assets/main.js", "/assets/main.js")]
    [InlineData("console/zones/a%20b", "/zones/a%20b")]
    [InlineData("console//evil.example", "/evil.example")]
    [InlineData("console/%2F%2Fevil.example", "/%2F%2Fevil.example")]
    [InlineData("console/%5Cevil.example", "/evil.example")]
    [InlineData("console/%5C%5Cevil.example/x", "/evil.example/x")]
    public async Task TheFormerHome_RedirectsToTheSamePageAtTheRoot(string path, string location)
    {
        PageReply reply = await _web.PageAsync(HttpMethod.Get, path);

        Assert.True(reply.Status == HttpStatusCode.Found, reply.ToString());
        Assert.Equal(location, reply.Header("Location"));
        AssertConsoleHeaders(reply);
    }

    [Fact]
    public async Task ThePolicy_AllowsOnlyThisOrigin_AndNoInlineScriptOrStyle()
    {
        PageReply reply = await _web.PageAsync(HttpMethod.Get, "");
        string policy = reply.Header("Content-Security-Policy") ?? "";

        string[] directives = [.. policy.Split(';').Select(static d => d.Trim()).Where(static d => d.Length > 0)];
        Assert.Contains("default-src 'none'", directives);
        Assert.Contains("script-src 'self'", directives);
        Assert.Contains("style-src 'self'", directives);
        Assert.Contains("connect-src 'self'", directives);
        Assert.Contains("base-uri 'none'", directives);
        Assert.Contains("frame-ancestors 'none'", directives);
        Assert.DoesNotContain("unsafe", policy, StringComparison.Ordinal);
        Assert.DoesNotContain("data:", policy, StringComparison.Ordinal);
        Assert.DoesNotContain("*", policy, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheOldConsolesFiles_AreGone()
    {
        foreach (string old in (string[])["js/main.js", "css/main.css", "json/readme.txt"])
            Assert.Equal(await ReadConsoleFileAsync("index.html"), (await _web.PageAsync(HttpMethod.Get, old)).Body);

        Assert.False(Directory.Exists(Path.Combine(AppContext.BaseDirectory, "www")));
    }

    [Theory]
    [InlineData("api")]
    [InlineData("api/")]
    [InlineData("api/zones/list")]
    [InlineData("API/zones/list")]
    [InlineData("sso")]
    [InlineData("sso/callback")]
    public async Task ServerPaths_AreNotTheConsole(string path)
    {
        PageReply reply = await _web.PageAsync(HttpMethod.Get, path);

        Assert.Equal(HttpStatusCode.NotFound, reply.Status);
        Assert.Null(reply.Header("Content-Security-Policy"));
    }

    [Fact]
    public async Task TheApi_StillAnswersBesideTheConsole()
    {
        V1Reply reply = await _web.V1Async(HttpMethod.Get, "auth/methods");

        reply.Expect(HttpStatusCode.OK);
        Assert.True(reply.Json.GetProperty("local").GetBoolean());

        PageReply missing = await _web.PageAsync(HttpMethod.Get, "api/v1/no-such-endpoint");
        Assert.Equal(HttpStatusCode.NotFound, missing.Status);
        Assert.StartsWith("application/problem+json", missing.Header("Content-Type"), StringComparison.Ordinal);
    }

    /// <summary>
    /// Every file the index page loads is served, and every module a console script imports exists, so a renamed
    /// file fails here rather than in a browser.
    /// </summary>
    [Fact]
    public async Task EveryFileThePageLoadsAndEveryImport_Exists()
    {
        string index = await ReadConsoleFileAsync("index.html");
        string[] loaded = [.. LoadedPathRegex().Matches(index).Select(static m => m.Groups["path"].Value)];
        Assert.NotEmpty(loaded);

        foreach (string path in loaded)
        {
            PageReply reply = await _web.PageAsync(HttpMethod.Get, path.TrimStart('/'));
            Assert.True(reply.Status == HttpStatusCode.OK, path + ": " + reply.Status);
        }

        string assets = Path.Combine(ConsoleFolder, "assets");
        int imports = 0;
        foreach (string script in Directory.EnumerateFiles(assets, "*.js"))
        {
            string text = await File.ReadAllTextAsync(script, TestContext.Current.CancellationToken);
            foreach (Match import in ImportRegex().Matches(text))
            {
                string target = Path.Combine(assets, import.Groups["path"].Value);
                Assert.True(File.Exists(target), Path.GetFileName(script) + " imports a missing " + target);
                imports++;
            }
        }

        Assert.True(imports > 0, "No imports were found, so the pattern no longer matches the scripts.");
    }

    /// <summary>The policy blocks inline script and style attributes, so no console file may rely on either.</summary>
    [Fact]
    public async Task NoConsoleFile_UsesInlineScriptOrStyleAttributes()
    {
        foreach (string file in Directory.EnumerateFiles(ConsoleFolder, "*", SearchOption.AllDirectories))
        {
            if (Path.GetExtension(file) is not (".html" or ".js"))
                continue;

            string text = await File.ReadAllTextAsync(file, TestContext.Current.CancellationToken);
            Assert.DoesNotMatch(StyleAttributeRegex(), text);
            Assert.DoesNotMatch(InlineScriptRegex(), text);
            Assert.DoesNotMatch(EventHandlerAttributeRegex(), text);
        }
    }

    private static void AssertConsoleHeaders(PageReply reply)
    {
        Assert.Equal(
            "default-src 'none'; script-src 'self'; style-src 'self'; img-src 'self'; font-src 'self'; "
            + "connect-src 'self'; manifest-src 'self'; base-uri 'none'; form-action 'self'; frame-ancestors 'none'",
            reply.Header("Content-Security-Policy")
        );
        Assert.Equal("nosniff", reply.Header("X-Content-Type-Options"));
        Assert.Equal("same-origin", reply.Header("Referrer-Policy"));
        Assert.Equal("DENY", reply.Header("X-Frame-Options"));
        Assert.Equal("no-cache", reply.Header("Cache-Control"));
    }

    private static Task<string> ReadConsoleFileAsync(string file) =>
        File.ReadAllTextAsync(Path.Combine(ConsoleFolder, file), TestContext.Current.CancellationToken);

    [GeneratedRegex("""(?:src|href)="(?<path>/assets/[^"]+)""")]
    private static partial Regex LoadedPathRegex();

    [GeneratedRegex("""(?:from|import)\s+"\./(?<path>[^"]+)""")]
    private static partial Regex ImportRegex();

    [GeneratedRegex("""\sstyle\s*=""", RegexOptions.IgnoreCase)]
    private static partial Regex StyleAttributeRegex();

    [GeneratedRegex("""<script(?![^>]*\ssrc=)[^>]*>""", RegexOptions.IgnoreCase)]
    private static partial Regex InlineScriptRegex();

    [GeneratedRegex("""\son[a-z]+\s*=\s*["']""", RegexOptions.IgnoreCase)]
    private static partial Regex EventHandlerAttributeRegex();
}
