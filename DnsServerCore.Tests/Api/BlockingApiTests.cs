using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using DnsServerCore.Api;
using DnsServerCore.Tests.Auth;
using Xunit;

namespace DnsServerCore.Tests.Api;

/// <summary>A running web service whose block lists download from a table the tests fill in.</summary>
public sealed class BlockingWebService : IAsyncLifetime
{
    private WebServiceHarness? _harness;

    internal ConcurrentDictionary<string, string> Lists { get; } = new();

    internal WebServiceHarness Harness => _harness ?? throw new InvalidOperationException("Not initialized.");

    public async ValueTask InitializeAsync()
    {
        _harness = await WebServiceHarness.StartAsync(blockLists: Lists);
    }

    public async ValueTask DisposeAsync()
    {
        if (_harness is not null)
            await _harness.DisposeAsync();
    }
}

/// <summary>
/// /api/v1/blocking: lists and their downloads, groups, rules with import and export, the check, how a blocked name
/// is answered, and the network's pause. Each test uses names of its own, since the tests share one server.
/// </summary>
public sealed class BlockingApiTests : IClassFixture<BlockingWebService>
{
    private const HttpStatusCode Ok = HttpStatusCode.OK;
    private const HttpStatusCode Created = HttpStatusCode.Created;
    private const HttpStatusCode Gone = HttpStatusCode.NotFound;
    private const string Lists = "blocking/lists";
    private const string Groups = "blocking/groups";
    private const string Rules = "blocking/rules";
    private const string Import = "blocking/rules/import";
    private const string Settings = "blocking/settings";
    private const string Pause = "blocking/pause";

    private static readonly string[] None = [];

    private readonly WebServiceHarness _web;
    private readonly ConcurrentDictionary<string, string> _lists;

    public BlockingApiTests(BlockingWebService running)
    {
        _web = running.Harness;
        _lists = running.Lists;
    }

    private IApiHost Host => _web.WebService;

    [Fact]
    public async Task AList_IsAdded_Downloaded_Changed_AndDeleted()
    {
        const string Url = "https://lists.test/api-ads.txt";
        _lists[Url] = "! Title: Api Ads\n||api-ads.example^\n||api-tracker.example^\n";

        V1Reply added = (await PostAsync(Lists, new { url = Url, name = (string?)null, action = "block" }))
            .Expect(Created);
        long id = Id(added);
        Assert.Equal(
            [
                "id", "name", "url", "file", "action", "format", "enabled", "entryCount", "hitsToday",
                "lastUpdatedAt", "lastError",
            ],
            Fields(added.Json)
        );
        Assert.Equal("lists.test", Text(added.Json, "name"));
        Assert.Equal(JsonValueKind.Null, added.Json.GetProperty("file").ValueKind);
        Assert.Equal(JsonValueKind.Null, added.Json.GetProperty("lastUpdatedAt").ValueKind);

        await Host.Blocking.IdleAsync();
        JsonElement list = (await ItemsAsync(Lists)).Single(l => l.GetProperty("id").GetInt64() == id);
        Assert.Equal("Api Ads", Text(list, "name"));
        Assert.Equal("adblock", Text(list, "format"));
        Assert.Equal(2, list.GetProperty("entryCount").GetInt64());
        Assert.Equal("block", Text(list, "action"));

        // New lists join Everyone.
        JsonElement everyone = (await ItemsAsync(Groups)).Single(static g => g.GetProperty("builtIn").GetBoolean());
        Assert.Contains(id, everyone.GetProperty("listIds").EnumerateArray().Select(static l => l.GetInt64()));

        (await PostAsync(Lists, new { url = Url, action = "allow" })).Expect(HttpStatusCode.Conflict, "conflict");
        AssertInvalid(await PostAsync(Lists, new { url = "file:///etc/hosts", action = "block" }), "url");
        AssertInvalid(await PostAsync(Lists, new { name = "x" }), "url");

        V1Reply off = (await PatchAsync(Lists + "/" + id, new { enabled = false, name = "Mine" })).Expect(Ok);
        Assert.False(off.Json.GetProperty("enabled").GetBoolean());
        Assert.Equal("Mine", Text(off.Json, "name"));
        Assert.Equal(2, off.Json.GetProperty("entryCount").GetInt64());

        (await PostAsync(Lists + "/" + id + "/update")).Expect(HttpStatusCode.Accepted);
        (await PostAsync(Lists + "/update")).Expect(HttpStatusCode.Accepted);
        (await PostAsync(Lists + "/999999/update")).Expect(Gone);
        (await PatchAsync(Lists + "/999999", new { enabled = true })).Expect(Gone);

        (await DeleteAsync(Lists + "/" + id)).Expect(HttpStatusCode.NoContent);
        (await DeleteAsync(Lists + "/" + id)).Expect(Gone);
    }

    /// <summary>
    /// A list may read a file in the config folder's blocklists folder, named by its file name alone. Anything that
    /// names a path, a file URL included, is refused, so the API can't read a file anywhere else.
    /// </summary>
    [Fact]
    public async Task AList_MayReadAFileInTheBlocklistsFolder_ByNameOnly()
    {
        V1Reply added = (await PostAsync(Lists, new { file = "api-missing.txt", action = "allow" })).Expect(Created);
        long id = Id(added);
        Assert.Equal(JsonValueKind.Null, added.Json.GetProperty("url").ValueKind);
        Assert.Equal("api-missing.txt", Text(added.Json, "file"));
        Assert.Equal("api-missing.txt", Text(added.Json, "name"));

        await Host.Blocking.IdleAsync();
        JsonElement list = (await ItemsAsync(Lists)).Single(l => l.GetProperty("id").GetInt64() == id);
        Assert.Equal("There is no file 'api-missing.txt' in the blocklists folder.", Text(list, "lastError"));

        (await PostAsync(Lists, new { file = "api-missing.txt", action = "block" }))
            .Expect(HttpStatusCode.Conflict, "conflict");
        foreach (string bad in (string[])["../porter.db", "/etc/hosts", "file:///etc/hosts", "sub/a.txt", "..", ""])
            AssertInvalid(await PostAsync(Lists, new { file = bad, action = "block" }), "file");

        AssertInvalid(
            await PostAsync(Lists, new { url = "https://lists.test/both.txt", file = "both.txt", action = "block" }),
            "file"
        );

        V1Reply moved = (await PatchAsync(Lists + "/" + id, new { url = "https://lists.test/api-moved.txt" }))
            .Expect(Ok);
        Assert.Equal("https://lists.test/api-moved.txt", Text(moved.Json, "url"));
        Assert.Equal(JsonValueKind.Null, moved.Json.GetProperty("file").ValueKind);
        AssertInvalid(await PatchAsync(Lists + "/" + id, new { file = "../porter.db" }), "file");

        (await DeleteAsync(Lists + "/" + id)).Expect(HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task ThePresets_AreListsWithAnHttpsAddress()
    {
        JsonElement[] presets = await ItemsAsync("blocking/list-presets");

        Assert.NotEmpty(presets);
        foreach (JsonElement preset in presets)
        {
            Assert.Equal(["family", "name", "url", "format", "description"], Fields(preset));
            Assert.StartsWith("https://", Text(preset, "url"), StringComparison.Ordinal);
        }

        Assert.Equal(presets.Length, presets.Select(static p => Text(p, "url")).Distinct().Count());
    }

    [Fact]
    public async Task AGroup_IsAdded_GivenLists_AndDeleted_AndEveryoneCantGo()
    {
        const string Url = "https://lists.test/api-group.txt";
        _lists[Url] = "api-group.example\n";
        long listId = Id((await PostAsync(Lists, new { url = Url, action = "block" })).Expect(Created));

        V1Reply added = (await PostAsync(Groups, new { name = "Api Kids", listIds = new[] { listId } }))
            .Expect(Created);
        long id = Id(added);
        Assert.Equal(["id", "name", "listIds", "deviceCount", "builtIn"], Fields(added.Json));
        Assert.False(added.Json.GetProperty("builtIn").GetBoolean());

        (await PostAsync(Groups, new { name = "api kids" })).Expect(HttpStatusCode.Conflict, "conflict");
        AssertInvalid(await PostAsync(Groups, new { name = "Api Other", listIds = new[] { 999999L } }), "listIds");
        AssertInvalid(await PostAsync(Groups, new { listIds = Array.Empty<long>() }), "name");

        V1Reply emptied = (await PatchAsync(Groups + "/" + id, new { listIds = Array.Empty<long>() })).Expect(Ok);
        Assert.Empty(emptied.Json.GetProperty("listIds").EnumerateArray());
        Assert.Equal("Api Kids", Text(emptied.Json, "name"));

        JsonElement builtIn = (await ItemsAsync(Groups)).Single(static g => g.GetProperty("builtIn").GetBoolean());
        string everyone = Groups + "/" + builtIn.GetProperty("id").GetInt64();
        (await DeleteAsync(everyone)).Expect(HttpStatusCode.Conflict, "conflict");
        (await PatchAsync(everyone, new { name = "All" })).Expect(HttpStatusCode.Conflict, "conflict");

        (await DeleteAsync(Groups + "/" + id)).Expect(HttpStatusCode.NoContent);
        (await DeleteAsync(Groups + "/" + id)).Expect(Gone);
    }

    [Fact]
    public async Task ARule_IsAdded_Listed_Changed_AndDeleted()
    {
        object first = new { action = "block", kind = "domain", value = "||Api-Rule.Example^", comment = "noisy" };
        V1Reply added = (await PostAsync(Rules, first)).Expect(Created);
        long id = Id(added);

        Assert.Equal(
            ["id", "action", "kind", "value", "scope", "hitsToday", "createdAt", "comment"],
            Fields(added.Json)
        );
        Assert.Equal("api-rule.example", Text(added.Json, "value"));
        Assert.Equal("everyone", Text(added.Json.GetProperty("scope"), "type"));
        Assert.Equal(JsonValueKind.Null, added.Json.GetProperty("scope").GetProperty("id").ValueKind);

        (await PostAsync(Rules, new { action = "block", kind = "domain", value = "api-rule.example" }))
            .Expect(HttpStatusCode.Conflict, "conflict");

        const string Block = "block";
        const string Domain = "domain";
        const string X = "x.example";
        (string Field, object Body)[] refused =
        [
            ("value", new { action = Block, kind = Domain, value = "not a domain" }),
            ("value", new { action = Block, kind = "pattern", value = "(unclosed" }),
            ("scope", new { action = Block, kind = Domain, value = X, scope = new { type = "group", id = "999999" } }),
            ("scope", new { action = Block, kind = Domain, value = X, scope = new { type = "device", id = "nobody" } }),
            ("scope", new { action = Block, kind = Domain, value = X, scope = new { type = "group" } }),
            ("action", new { kind = Domain, value = X }),
        ];
        foreach ((string field, object body) in refused)
            AssertInvalid(await PostAsync(Rules, body), field);

        await PostAsync(Rules, new { action = "allow", kind = "pattern", value = @"^api-rule-[0-9]+\." });

        Assert.Equal(2, (await ItemsAsync(Rules + "?q=api-rule")).Length);
        Assert.Single(await ItemsAsync(Rules + "?q=api-rule&action=allow"));
        Assert.Single(await ItemsAsync(Rules + "?q=api-rule&kind=domain&scope=everyone"));
        Assert.Empty(await ItemsAsync(Rules + "?q=api-rule&scope=group:999999"));
        (await GetAsync(Rules + "?action=maybe")).Expect(HttpStatusCode.BadRequest, "bad-request");
        (await GetAsync(Rules + "?scope=nearby")).Expect(HttpStatusCode.BadRequest, "bad-request");

        // A page at a time.
        V1Reply pageOne = (await GetAsync(Rules + "?q=api-rule&limit=1")).Expect(Ok);
        string? cursor = Text(pageOne.Json, "nextCursor");
        Assert.NotNull(cursor);
        V1Reply pageTwo = (await GetAsync(Rules + "?q=api-rule&limit=1&cursor=" + cursor)).Expect(Ok);
        Assert.Equal(JsonValueKind.Null, pageTwo.Json.GetProperty("nextCursor").ValueKind);
        Assert.NotEqual(
            pageOne.Json.GetProperty("items")[0].GetProperty("id").GetInt64(),
            pageTwo.Json.GetProperty("items")[0].GetProperty("id").GetInt64()
        );

        V1Reply changed = (await PatchAsync(Rules + "/" + id, new { action = "allow", comment = "" })).Expect(Ok);
        Assert.Equal("allow", Text(changed.Json, "action"));
        Assert.Equal("api-rule.example", Text(changed.Json, "value"));
        Assert.Equal(JsonValueKind.Null, changed.Json.GetProperty("comment").ValueKind);
        AssertInvalid(await PatchAsync(Rules + "/" + id, new { kind = "pattern" }), "kind");
        (await PatchAsync(Rules + "/999999", new { action = "allow" })).Expect(Gone);

        (await DeleteAsync(Rules + "/" + id)).Expect(HttpStatusCode.NoContent);
        (await DeleteAsync(Rules + "/" + id)).Expect(Gone);
    }

    [Fact]
    public async Task Rules_ImportFromLines_AndRoundTripThroughTheJsonExport()
    {
        string lines = string.Join(
            '\n',
            "# mine",
            "api-import-a.example",
            "0.0.0.0 api-import-b.example",
            "||api-import-c.example^",
            "not a domain",
            "api-import-a.example"
        );

        V1Reply imported = (await PostAsync(Import, new { action = "block", format = "lines", text = lines }))
            .Expect(Ok);
        Assert.Equal(3, imported.Json.GetProperty("added").GetInt32());
        Assert.Equal(1, imported.Json.GetProperty("duplicates").GetInt32());
        Assert.Equal(
            ["not a domain"],
            imported.Json.GetProperty("invalid").EnumerateArray().Select(static l => l.GetString())
        );

        V1Reply export = (await GetAsync(Rules + "/export")).Expect(Ok);
        JsonElement[] mine =
        [
            .. export.Json.EnumerateArray().Where(
                static r => Text(r, "value")?.StartsWith("api-import-", StringComparison.Ordinal) == true
            ),
        ];
        Assert.Equal(3, mine.Length);
        Assert.Equal(["action", "kind", "value", "scope", "comment"], Fields(mine[0]));

        // Importing the export again adds nothing.
        string json = "[" + string.Join(',', mine.Select(static r => r.GetRawText())) + "]";
        V1Reply again = (await PostAsync(Import, new { format = "json", text = json })).Expect(Ok);
        Assert.Equal(0, again.Json.GetProperty("added").GetInt32());
        Assert.Equal(3, again.Json.GetProperty("duplicates").GetInt32());

        V1Reply plain = await GetAsync(Rules + "/export?format=lines&action=block&scope=everyone");
        Assert.Equal(Ok, plain.Status);
        Assert.StartsWith("text/plain", plain.ContentType, StringComparison.Ordinal);

        AssertInvalid(await PostAsync(Import, new { format = "csv", text = "x" }), "format");
        AssertInvalid(await PostAsync(Import, new { format = "json", text = "{not json" }), "text");
        AssertInvalid(await PostAsync(Import, new { format = "lines", text = "a.example" }), "action");
        (await GetAsync(Rules + "/export?format=xml")).Expect(HttpStatusCode.BadRequest, "bad-request");
    }

    /// <summary>
    /// The check gives one verdict per group, each naming what decided, and the lists that have the name but the
    /// group doesn't use.
    /// </summary>
    [Fact]
    public async Task TheCheck_SaysWhatEachGroupDecides_AndWhichUnusedListsMatch()
    {
        const string Url = "https://lists.test/api-check.txt";
        _lists[Url] = "api-check.example\n";
        long listId = Id(
            (await PostAsync(Lists, new { url = Url, name = "Check list", action = "block" })).Expect(Created)
        );
        await Host.Blocking.IdleAsync();

        long groupId = Id(
            (await PostAsync(Groups, new { name = "Api Check", listIds = Array.Empty<long>() })).Expect(Created)
        );

        JsonElement[] verdicts = await ItemsAsync("blocking/check?domain=Sub.Api-Check.Example");

        JsonElement everyone = verdicts.Single(v => v.GetProperty("groupId").GetInt64() != groupId);
        Assert.Equal(["groupId", "deviceId", "verdict", "matched", "unusedMatches"], Fields(everyone));
        Assert.Equal("blocked", Text(everyone, "verdict"));
        JsonElement matched = everyone.GetProperty("matched");
        Assert.Equal("list", Text(matched, "source"));
        Assert.Equal(listId, matched.GetProperty("listId").GetInt64());
        Assert.Equal("Check list", Text(matched, "listName"));
        Assert.Equal("api-check.example", Text(matched, "rule"));
        Assert.Empty(everyone.GetProperty("unusedMatches").EnumerateArray());

        JsonElement other = verdicts.Single(v => v.GetProperty("groupId").GetInt64() == groupId);
        Assert.Equal("allowed", Text(other, "verdict"));
        Assert.Equal(JsonValueKind.Null, other.GetProperty("matched").ValueKind);
        Assert.Equal(listId, other.GetProperty("unusedMatches")[0].GetProperty("listId").GetInt64());

        (await GetAsync("blocking/check")).Expect(HttpStatusCode.BadRequest, "bad-request");
        (await GetAsync("blocking/check?domain=x.example&device=nobody"))
            .Expect(HttpStatusCode.BadRequest, "bad-request");

        await DeleteAsync(Groups + "/" + groupId);
        await DeleteAsync(Lists + "/" + listId);
    }

    [Fact]
    public async Task Settings_AreReadAndReplaced_AndABadValueNamesItsField()
    {
        V1Reply before = (await GetAsync(Settings)).Expect(Ok);
        Assert.Equal(
            ["answer", "customAddresses", "answerTtl", "updateIntervalHours", "txtReport", "bypassNetworks"],
            Fields(before.Json)
        );

        string[] custom = ["192.0.2.250", "2001:db8::250"];
        V1Reply replaced = (await PutAsync(Settings, SettingsBody("customAddress", custom, 12, 45))).Expect(Ok);
        Assert.Equal("customAddress", Text(replaced.Json, "answer"));
        Assert.Equal(
            custom,
            replaced.Json.GetProperty("customAddresses").EnumerateArray().Select(static a => a.GetString())
        );
        Assert.Equal(45, replaced.Json.GetProperty("answerTtl").GetInt64());
        Assert.Equal(12, replaced.Json.GetProperty("updateIntervalHours").GetInt32());
        Assert.Equal(12, Host.Blocking.UpdateIntervalHours);

        AssertInvalid(await PutAsync(Settings, SettingsBody("customAddress", None, 24)), "customAddresses");
        AssertInvalid(await PutAsync(Settings, SettingsBody("nxDomain", ["not-an-ip"], 24)), "customAddresses");
        AssertInvalid(await PutAsync(Settings, SettingsBody("nxDomain", None, 999)), "updateIntervalHours");
        AssertInvalid(await PutAsync(Settings, SettingsBody(null, None, 24)), "answer");

        // Put back, since the tests share the server.
        (await PutAsync(Settings, SettingsBody("nxDomain", None, 24))).Expect(Ok);
    }

    [Fact]
    public async Task ThePause_StartsAndEnds_AndRefusesABadLength()
    {
        V1Reply paused = (await PutAsync(Pause, new { minutes = 15 })).Expect(Ok);
        Assert.Equal(["paused", "until", "devices"], Fields(paused.Json));
        Assert.True(paused.Json.GetProperty("paused").GetBoolean());
        Assert.True(paused.Json.GetProperty("until").GetDateTime() > DateTime.UtcNow.AddMinutes(14));

        V1Reply open = (await PutAsync(Pause, new { minutes = (int?)null })).Expect(Ok);
        Assert.True(open.Json.GetProperty("paused").GetBoolean());
        Assert.Equal(JsonValueKind.Null, open.Json.GetProperty("until").ValueKind);

        AssertInvalid(await PutAsync(Pause, new { minutes = 0 }), "minutes");

        V1Reply resumed = (await DeleteAsync(Pause)).Expect(Ok);
        Assert.False(resumed.Json.GetProperty("paused").GetBoolean());
        Assert.False((await GetAsync(Pause)).Json.GetProperty("paused").GetBoolean());
    }

    /// <summary>View reads, modify changes and resumes a pause, and delete removes.</summary>
    [Fact]
    public async Task TheBlockingSection_AsksForViewModifyAndDelete()
    {
        string username = await _web.CreateUserAsync("blocking-viewer");
        object grants = new
        {
            users = new[] { new { username, view = true, modify = true, delete = false } },
            groups = Array.Empty<object>(),
        };
        (await PutAsync("permissions/blocking", grants)).Expect(Ok);

        string session = await _web.WebSignInAsync(username);
        (await _web.V1Async(HttpMethod.Get, Lists, session: session)).Expect(Ok);
        (await _web.V1Async(HttpMethod.Put, Pause, new { minutes = 1 }, session)).Expect(Ok);
        (await _web.V1Async(HttpMethod.Delete, Pause, session: session)).Expect(Ok);
        (await _web.V1Async(HttpMethod.Delete, Rules + "/999999", session: session))
            .Expect(HttpStatusCode.Forbidden, "forbidden");
    }

    private static object SettingsBody(string? answer, string[] customAddresses, int hours, int answerTtl = 30) =>
        new
        {
            answer,
            customAddresses,
            answerTtl,
            updateIntervalHours = hours,
            txtReport = true,
            bypassNetworks = None,
        };

    private static string?[] Fields(JsonElement value) => [.. value.EnumerateObject().Select(static p => p.Name)];

    private static string? Text(JsonElement value, string field) => value.GetProperty(field).GetString();

    private static long Id(V1Reply reply) => reply.Json.GetProperty("id").GetInt64();

    /// <summary>Asserts a 422 whose errors name the field.</summary>
    private static void AssertInvalid(V1Reply reply, string field)
    {
        reply.Expect(HttpStatusCode.UnprocessableEntity, "validation-failed");
        Assert.True(reply.Json.GetProperty("errors").TryGetProperty(field, out _), reply.ToString());
    }

    private async Task<V1Reply> SendAsync(HttpMethod method, string path, object? body = null) =>
        await _web.V1Async(method, path, body, await _web.AdminSessionAsync());

    private Task<V1Reply> GetAsync(string path) => SendAsync(HttpMethod.Get, path);

    private Task<V1Reply> PostAsync(string path, object? body = null) => SendAsync(HttpMethod.Post, path, body);

    private Task<V1Reply> PutAsync(string path, object body) => SendAsync(HttpMethod.Put, path, body);

    private Task<V1Reply> PatchAsync(string path, object body) => SendAsync(HttpMethod.Patch, path, body);

    private Task<V1Reply> DeleteAsync(string path) => SendAsync(HttpMethod.Delete, path);

    private async Task<JsonElement[]> ItemsAsync(string path) =>
        [.. (await GetAsync(path)).Expect(Ok).Json.GetProperty("items").EnumerateArray()];
}
