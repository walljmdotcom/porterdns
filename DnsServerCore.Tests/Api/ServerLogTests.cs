using System;
using System.Collections.Generic;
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
using Microsoft.Win32.SafeHandles;
using Xunit;

namespace DnsServerCore.Tests.Api;

/// <summary>
/// /api/v1/logs: the server's day files, read a page at a time backward from the end with a keyset cursor, and
/// downloaded or deleted whole. The harness turns logging off, so each test writes its own day file.
/// </summary>
public sealed class ServerLogTests : IClassFixture<RunningWebService>
{
    private readonly WebServiceHarness _web;

    public ServerLogTests(RunningWebService running)
    {
        _web = running.Harness;
    }

    private string LogFolder => ((IApiHost)_web.WebService).Log.LogFolderAbsolutePath;

    [Fact]
    public async Task Files_AreListedNewestFirst_WithTheirSize_AndOnlyByDate()
    {
        string session = await _web.AdminSessionAsync();
        WriteDay("2001-02-03", "[2001-02-03 10:00:00 UTC] a");
        WriteDay("2001-02-04", "[2001-02-04 10:00:00 UTC] bb");
        WriteDay("not-a-date", "x");

        JsonElement[] items = Items(await _web.V1Async(HttpMethod.Get, "logs", session: session));
        string[] dates = [.. items.Select(static item => item.GetProperty("date").GetString() ?? "")];

        Assert.DoesNotContain("not-a-date", dates);
        Assert.True(Array.IndexOf(dates, "2001-02-04") < Array.IndexOf(dates, "2001-02-03"), string.Join(",", dates));
        JsonElement file = items.Single(static item => item.GetProperty("date").GetString() == "2001-02-04");
        long size = new FileInfo(Path.Combine(LogFolder, "2001-02-04.log")).Length;
        Assert.Equal(size, file.GetProperty("sizeBytes").GetInt64());
    }

    [Theory]
    [InlineData(7, 3, new[] { 3, 3, 1 })]
    [InlineData(6, 3, new[] { 3, 3 })]
    [InlineData(3, 3, new[] { 3 })]
    [InlineData(2, 100, new[] { 2 })]
    [InlineData(1, 1, new[] { 1 })]
    public async Task Pages_GoBackwardFromTheEnd_InFileOrder_AndTheLastHasNoCursor(int count, int limit, int[] sizes)
    {
        string session = await _web.AdminSessionAsync();
        string date = $"2002-01-{(count * 2) + (limit % 7):00}";
        WriteDay(date, [.. Enumerable.Range(1, count).Select(static i => $"[2002-01-01 10:00:{i:00} UTC] entry {i}")]);

        List<string> seen = [];
        string? cursor = null;
        foreach (int size in sizes)
        {
            V1Reply page = await _web.V1Async(HttpMethod.Get, PagePath(date, limit, cursor), session: session);
            JsonElement[] items = Items(page);
            Assert.Equal(size, items.Length);
            seen.InsertRange(0, items.Select(static item => item.GetProperty("text").GetString() ?? ""));
            cursor = page.Json.GetProperty("nextCursor").GetString();
        }

        Assert.Null(cursor);
        Assert.Equal(Enumerable.Range(1, count).Select(static i => "entry " + i), seen);
    }

    [Fact]
    public async Task AnEntry_KeepsItsContinuationLines_AndItsTimeInUtc()
    {
        string session = await _web.AdminSessionAsync();
        WriteDay(
            "2003-03-03",
            "orphan line before any stamp",
            "[2003-03-03 08:15:30 UTC] Failed to bind",
            "System.Exception: boom\r",
            "   at Somewhere()",
            "[2003-03-03 08:16:00 UTC] After"
        );

        JsonElement[] items = Items(await _web.V1Async(HttpMethod.Get, "logs/2003-03-03", session: session));

        Assert.Equal(3, items.Length);
        Assert.Equal(JsonValueKind.Null, items[0].GetProperty("at").ValueKind);
        Assert.Equal("orphan line before any stamp", items[0].GetProperty("text").GetString());
        Assert.Equal("2003-03-03T08:15:30.000Z", items[1].GetProperty("at").GetString());
        Assert.Equal(
            "Failed to bind\nSystem.Exception: boom\n   at Somewhere()",
            items[1].GetProperty("text").GetString()
        );
        Assert.Equal("After", items[2].GetProperty("text").GetString());
        Assert.False(items[0].TryGetProperty("level", out _));
    }

    [Fact]
    public async Task Q_KeepsEntriesHoldingTheText_IgnoringCase()
    {
        string session = await _web.AdminSessionAsync();
        WriteDay(
            "2004-04-04",
            "[2004-04-04 01:00:00 UTC] Zone loaded",
            "[2004-04-04 01:00:01 UTC] Forwarder FAILED",
            "   at the TLS handshake",
            "[2004-04-04 01:00:02 UTC] zone saved",
            "[2004-04-04 01:00:03 UTC] Forwarder answered"
        );

        JsonElement[] zones = Items(await _web.V1Async(HttpMethod.Get, "logs/2004-04-04?q=ZONE", session: session));
        JsonElement[] tls = Items(await _web.V1Async(HttpMethod.Get, "logs/2004-04-04?q=tls", session: session));

        Assert.Equal(["Zone loaded", "zone saved"], zones.Select(static item => item.GetProperty("text").GetString()));
        Assert.Equal("Forwarder FAILED\n   at the TLS handshake", Assert.Single(tls).GetProperty("text").GetString());
    }

    [Theory]
    [InlineData("logs/2005-05-05?limit=0")]
    [InlineData("logs/2005-05-05?limit=1001")]
    [InlineData("logs/2005-05-05?limit=ten")]
    [InlineData("logs/2005-05-05?limit=-1")]
    [InlineData("logs/2005-05-05?limit=1&limit=2")]
    [InlineData("logs/2005-05-05?cursor=nope")]
    [InlineData("logs/2005-05-05?cursor=__________8")]
    public async Task ABadParameter_IsABadRequest(string path)
    {
        string session = await _web.AdminSessionAsync();
        WriteDay("2005-05-05", "[2005-05-05 01:00:00 UTC] x");

        (await _web.V1Async(HttpMethod.Get, path, session: session)).Expect(HttpStatusCode.BadRequest, "bad-request");
    }

    [Theory]
    [InlineData("logs/2006-13-01")]
    [InlineData("logs/1999-01-01")]
    [InlineData("logs/..%2Fwebservice.config")]
    [InlineData("logs/..%2F..%2Fetc%2Fpasswd/file")]
    [InlineData("logs/1999-01-01/file")]
    public async Task ADayWithNoFile_IsNotFound(string path)
    {
        string session = await _web.AdminSessionAsync();

        (await _web.V1Async(HttpMethod.Get, path, session: session)).Expect(HttpStatusCode.NotFound, "not-found");
        (await _web.V1Async(HttpMethod.Delete, path, session: session)).Expect(HttpStatusCode.NotFound, "not-found");
    }

    [Fact]
    public async Task AFile_DownloadsAsItIs()
    {
        string session = await _web.AdminSessionAsync();
        WriteDay("2007-07-07", "[2007-07-07 01:00:00 UTC] héllo", "second line");
        byte[] expected = await File.ReadAllBytesAsync(
            Path.Combine(LogFolder, "2007-07-07.log"),
            TestContext.Current.CancellationToken
        );

        V1Reply reply = await _web.V1Async(HttpMethod.Get, "logs/2007-07-07/file", session: session);

        reply.Expect(HttpStatusCode.OK);
        Assert.StartsWith("text/plain", reply.ContentType, StringComparison.Ordinal);
        Assert.Contains("attachment", reply.Header("Content-Disposition"), StringComparison.Ordinal);
        Assert.Contains("2007-07-07.log", reply.Header("Content-Disposition"), StringComparison.Ordinal);

        using HttpClient http = new() { BaseAddress = _web.BaseAddress };
        using HttpRequestMessage request = new(HttpMethod.Get, "api/v1/logs/2007-07-07/file");
        request.Headers.Add("Cookie", WebServiceHarness.ConsoleCookie + "=" + session);
        using HttpResponseMessage response = await http.SendAsync(request, TestContext.Current.CancellationToken);
        Assert.Equal(expected, await response.Content.ReadAsByteArrayAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task EachEndpoint_NeedsItsFlagOnLogs()
    {
        WriteDay("2008-08-08", "[2008-08-08 01:00:00 UTC] x");
        string user = await _web.CreateUserAsync("logs-viewer");
        User viewer = _web.AuthManager.GetUser(user) ?? throw new InvalidOperationException("No user.");
        _web.AuthManager.SetPermission(PermissionSection.Logs, viewer, PermissionFlag.View | PermissionFlag.Modify);
        string session = await _web.ConsoleSignInAsync(user);

        // Everyone holds logs: view, so a token without it stands in for a caller who lacks view.
        (_, string blind) = await _web.CreateApiTokenAsync(session, new { });
        foreach (string path in (string[])["logs", "logs/2008-08-08", "logs/2008-08-08/file"])
            AssertForbidden(await _web.V1WithTokenAsync(HttpMethod.Get, path, blind), "view");

        (await _web.V1Async(HttpMethod.Get, "logs/2008-08-08", session: session)).Expect(HttpStatusCode.OK);
        AssertForbidden(await _web.V1Async(HttpMethod.Delete, "logs/2008-08-08", session: session), "delete");
        Assert.True(File.Exists(Path.Combine(LogFolder, "2008-08-08.log")));

        (await _web.V1Async(HttpMethod.Get, "logs")).Expect(HttpStatusCode.Unauthorized, "unauthenticated");
    }

    [Fact]
    public async Task Deleting_RemovesTheDaysFile()
    {
        string session = await _web.AdminSessionAsync();
        WriteDay("2009-09-09", "[2009-09-09 01:00:00 UTC] x");

        (await _web.V1Async(HttpMethod.Delete, "logs/2009-09-09", session: session)).Expect(HttpStatusCode.NoContent);

        Assert.False(File.Exists(Path.Combine(LogFolder, "2009-09-09.log")));
        (await _web.V1Async(HttpMethod.Get, "logs/2009-09-09", session: session))
            .Expect(HttpStatusCode.NotFound, "not-found");
    }

    [Fact]
    public async Task Reader_JoinsLinesLongerThanAChunk()
    {
        string longText = new('x', 200_000);
        using TempLog log = TempLog.Lines(
            "[2010-01-01 00:00:00 UTC] first",
            "[2010-01-01 00:00:01 UTC] " + longText,
            "tail"
        );

        ServerLogPage page = await ReadAsync(log, long.MaxValue, 10);

        Assert.Equal(["first", longText + "\ntail"], page.Items.Select(static item => item.Text));
        Assert.Null(page.NextBefore);
        Assert.Equal(0, page.Items[0].Offset);
    }

    [Fact]
    public async Task Reader_StopsAtTheScanBudget_AndItsCursorCarriesOnWithoutGapsOrRepeats()
    {
        string[] lines =
        [
            .. Enumerable.Range(0, 3000)
                .Select(static i => $"[2010-01-01 00:00:00 UTC] line {i}" + (i % 100 == 0 ? " match" : "")),
        ];
        using TempLog log = TempLog.Lines(lines);

        List<string> found = [];
        long before = long.MaxValue;
        int pages = 0;
        while (true)
        {
            ServerLogPage page = await ReadAsync(log, before, 1000, "match", scanBudget: 4096);
            pages++;
            found.InsertRange(0, page.Items.Select(static item => item.Text));
            if (page.NextBefore is not long next)
                break;

            Assert.True(next < before);
            before = next;
        }

        Assert.True(pages > 1);
        Assert.Equal(Enumerable.Range(0, 30).Select(static i => $"line {i * 100} match"), found);
    }

    [Theory]
    [InlineData("")]
    [InlineData("\n")]
    [InlineData("\r\n\r\n")]
    public async Task Reader_GivesAnEmptyFileNoEntries(string content)
    {
        using TempLog log = TempLog.Raw(content);

        ServerLogPage page = await ReadAsync(log, long.MaxValue, 10);

        Assert.Empty(page.Items);
        Assert.Null(page.NextBefore);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(65536)]
    [InlineData(long.MaxValue)]
    public void Cursor_RoundTrips(long offset)
    {
        Assert.True(ServerLogReader.TryDecodeCursor(ServerLogReader.EncodeCursor(offset), out long decoded));
        Assert.Equal(offset, decoded);
    }

    [Theory]
    [InlineData("[2026-11-19 14:02:11 UTC] hello", true, "hello")]
    [InlineData("[2026-11-19 14:02:11 UTC] ", true, "")]
    [InlineData("[2026-11-19 14:02:11 Local] hi", true, "hi")]
    [InlineData("[2026-11-19 14:02:11 PST] hi", false, null)]
    [InlineData("[2026-13-19 14:02:11 UTC] hi", false, null)]
    [InlineData("2026-11-19 14:02:11 UTC] hi", false, null)]
    [InlineData("   at Something()", false, null)]
    [InlineData("", false, null)]
    public void Stamp_IsReadOnlyInTheLogsOwnFormat(string line, bool stamped, string? message)
    {
        Assert.Equal(stamped, ServerLogReader.TryParseStamp(line, out DateTime at, out string rest));
        if (stamped)
        {
            Assert.Equal(message, rest);
            Assert.Equal(DateTimeKind.Utc, at.Kind);
        }
    }

    private static async Task<ServerLogPage> ReadAsync(
        TempLog log,
        long before,
        int limit,
        string? filter = null,
        long scanBudget = ServerLogReader.DefaultScanBudget
    )
    {
        using SafeFileHandle handle = File.OpenHandle(log.Path);
        return await ServerLogReader.ReadPageAsync(
            handle,
            before,
            limit,
            filter,
            scanBudget,
            TestContext.Current.CancellationToken
        );
    }

    private static string PagePath(string date, int limit, string? cursor) =>
        "logs/" + date + "?limit=" + limit + (cursor is null ? "" : "&cursor=" + Uri.EscapeDataString(cursor));

    private void WriteDay(string date, params string[] lines)
    {
        Directory.CreateDirectory(LogFolder);
        string path = Path.Combine(LogFolder, date + ".log");
        File.WriteAllText(path, string.Join("\n", lines) + "\n", new UTF8Encoding(false));
    }

    private static JsonElement[] Items(V1Reply reply) =>
        [.. reply.Expect(HttpStatusCode.OK).Json.GetProperty("items").EnumerateArray()];

    private static void AssertForbidden(V1Reply reply, string flag)
    {
        reply.Expect(HttpStatusCode.Forbidden, "forbidden");
        JsonElement required = reply.Json.GetProperty("required");
        Assert.Equal("logs", required.GetProperty("section").GetString());
        Assert.Equal(flag, required.GetProperty("flag").GetString());
    }

    /// <summary>A log file in the temp folder, deleted on dispose.</summary>
    private sealed class TempLog : IDisposable
    {
        private TempLog(string content)
        {
            string name = "porterdns-log-" + Guid.NewGuid().ToString("N");
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), name);
            File.WriteAllText(Path, content, new UTF8Encoding(false));
        }

        public string Path { get; }

        public static TempLog Lines(params string[] lines) => new(string.Join("\n", lines) + "\n");

        public static TempLog Raw(string content) => new(content);

        public void Dispose() => File.Delete(Path);
    }
}
