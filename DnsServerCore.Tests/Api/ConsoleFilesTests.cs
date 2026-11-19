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
/// The new console at /console/: its files, the index page every client-side route gets, the 404 for a missing
/// asset, and its security headers, beside the old console at /, which stays as it was.
/// </summary>
public sealed partial class ConsoleFilesTests : IClassFixture<RunningWebService>
{
    private const string OldConsolePolicy =
        "default-src 'self'; script-src 'self' 'unsafe-inline' 'unsafe-eval'; style-src 'self' 'unsafe-inline'; "
        + "img-src 'self' data:; frame-ancestors 'none';";

    private static readonly string ConsoleFolder = Path.Combine(AppContext.BaseDirectory, "console");

    private readonly WebServiceHarness _web;

    public ConsoleFilesTests(RunningWebService running)
    {
        _web = running.Harness;
    }

    [Theory]
    [InlineData("console/")]
    [InlineData("console/login")]
    [InlineData("console/login?return=%2Fconsole%2Fzones")]
    [InlineData("console/zones")]
    [InlineData("console/zones/")]
    [InlineData("console/zones/core.home")]
    [InlineData("console/zones/1.168.192.in-addr.arpa/records")]
    [InlineData("console/system/tokens?q=a&q=b")]
    [InlineData("console/no-such-page")]
    [InlineData("console/index.html")]
    [InlineData("CONSOLE/zones")]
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
        PageReply reply = await _web.PageAsync(HttpMethod.Head, "console/zones");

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
        PageReply reply = await _web.PageAsync(HttpMethod.Get, "console/" + file);

        Assert.True(reply.Status == HttpStatusCode.OK, reply.ToString());
        Assert.Equal(mediaType, reply.Header("Content-Type"));
        Assert.Equal(await ReadConsoleFileAsync(file), reply.Body);
        Assert.NotNull(reply.Header("ETag"));
        AssertConsoleHeaders(reply);
    }

    [Theory]
    [InlineData("console/assets/missing.js")]
    [InlineData("console/assets/MISSING.css")]
    [InlineData("console/assets/nested/missing.js")]
    [InlineData("console/assets/index.html")]
    [InlineData("console/assets/")]
    [InlineData("console/assets")]
    [InlineData("console/assets/zones")]
    public async Task MissingAssets_Are404_NotTheIndexPage(string path)
    {
        PageReply reply = await _web.PageAsync(HttpMethod.Get, path);

        Assert.True(reply.Status == HttpStatusCode.NotFound, reply.ToString());
        Assert.Empty(reply.Body);
        AssertConsoleHeaders(reply);
    }

    [Theory]
    [InlineData("POST", "console/")]
    [InlineData("PUT", "console/zones")]
    [InlineData("DELETE", "console/login")]
    [InlineData("POST", "console/assets/main.js")]
    public async Task OtherMethods_Are404(string method, string path)
    {
        PageReply reply = await _web.PageAsync(new HttpMethod(method), path);

        Assert.True(reply.Status == HttpStatusCode.NotFound, reply.ToString());
        Assert.Empty(reply.Body);
    }

    [Theory]
    [InlineData("console", "/console/")]
    [InlineData("console?return=x", "/console/?return=x")]
    public async Task TheBarePath_RedirectsToTheConsoleRoot(string path, string location)
    {
        PageReply reply = await _web.PageAsync(HttpMethod.Get, path);

        Assert.Equal(HttpStatusCode.Found, reply.Status);
        Assert.Equal(location, reply.Header("Location"));
    }

    [Fact]
    public async Task ThePolicy_AllowsOnlyThisOrigin_AndNoInlineScriptOrStyle()
    {
        PageReply reply = await _web.PageAsync(HttpMethod.Get, "console/");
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
    public async Task TheOldConsole_KeepsItsPageAndPolicy()
    {
        PageReply index = await _web.PageAsync(HttpMethod.Get, "");
        PageReply script = await _web.PageAsync(HttpMethod.Get, "js/main.js");

        Assert.True(index.Status == HttpStatusCode.OK, index.ToString());
        Assert.Equal(
            await File.ReadAllTextAsync(
                Path.Combine(AppContext.BaseDirectory, "www", "index.html"),
                TestContext.Current.CancellationToken
            ),
            index.Body
        );
        Assert.Equal(OldConsolePolicy, index.Header("Content-Security-Policy"));
        Assert.Equal(HttpStatusCode.OK, script.Status);
        Assert.Equal(OldConsolePolicy, script.Header("Content-Security-Policy"));
    }

    [Theory]
    [InlineData("consoles/")]
    [InlineData("console-old/zones")]
    [InlineData("www/console/")]
    public async Task PathsThatOnlyStartLikeTheConsole_AreNotIt(string path)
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

    [GeneratedRegex("""(?:src|href)="(?<path>/console/[^"]+)""")]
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
