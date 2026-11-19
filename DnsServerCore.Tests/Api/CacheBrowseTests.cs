using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using DnsServerCore.Tests.Auth;
using DnsServerCore.Tests.EndToEnd;
using TechnitiumLibrary.Net.Dns.ResourceRecords;
using Xunit;

namespace DnsServerCore.Tests.Api;

/// <summary>
/// /api/v1/cache: what the resolver cached at a name, the names below it paged by label, and removing a name, its
/// subtree, or everything. Each test fills the cache by looking names up through this server.
/// </summary>
public sealed class CacheBrowseTests : IClassFixture<ForwardingWebService>
{
    private readonly WebServiceHarness _web;
    private readonly FakeUpstream _upstream;

    public CacheBrowseTests(ForwardingWebService running)
    {
        _web = running.Harness;
        _upstream = running.Upstream;
    }

    [Fact]
    public async Task AName_ShowsItsRecordsWithTimeLeft_AndTheNamesBelowIt()
    {
        await CacheAsync("www.shown.example", "198.51.100.1", 600);
        await CacheAsync("api.shown.example", "198.51.100.2", 600);

        JsonElement parent = (await BrowseAsync(("name", "Shown.Example."))).Expect(HttpStatusCode.OK).Json;
        JsonElement www = (await BrowseAsync(("name", "www.shown.example"))).Expect(HttpStatusCode.OK).Json;

        Assert.Equal(
            ["name", "totalEntries", "records", "children", "nextCursor"],
            parent.EnumerateObject().Select(static field => field.Name)
        );
        Assert.Equal("shown.example", parent.GetProperty("name").GetString());
        Assert.Empty(parent.GetProperty("records").EnumerateArray());
        Assert.Equal(
            ["api.shown.example", "www.shown.example"],
            parent.GetProperty("children").EnumerateArray().Select(static c => c.GetProperty("name").GetString())
        );
        Assert.All(
            parent.GetProperty("children").EnumerateArray(),
            static child => Assert.Equal(1, child.GetProperty("recordCount").GetInt32())
        );
        Assert.Equal(JsonValueKind.Null, parent.GetProperty("nextCursor").ValueKind);
        Assert.True(parent.GetProperty("totalEntries").GetInt64() >= 2);

        JsonElement record = Assert.Single(www.GetProperty("records").EnumerateArray());
        Assert.Equal(
            ["type", "ttlRemaining", "data", "negative", "rcode", "stale"],
            record.EnumerateObject().Select(static field => field.Name)
        );
        Assert.Equal("A", record.GetProperty("type").GetString());
        Assert.Equal("198.51.100.1", record.GetProperty("data").GetString());
        Assert.InRange(record.GetProperty("ttlRemaining").GetUInt32(), 590u, 600u);
        Assert.False(record.GetProperty("negative").GetBoolean());
        Assert.Equal(JsonValueKind.Null, record.GetProperty("rcode").ValueKind);
        Assert.False(record.GetProperty("stale").GetBoolean());
    }

    [Fact]
    public async Task TheRoot_ListsTopLevelNames()
    {
        await CacheAsync("www.rootlisted.example", "198.51.100.3");

        JsonElement root = (await BrowseAsync()).Expect(HttpStatusCode.OK).Json;

        Assert.Equal("", root.GetProperty("name").GetString());
        Assert.Contains(
            "example",
            root.GetProperty("children").EnumerateArray().Select(static c => c.GetProperty("name").GetString())
        );
    }

    [Fact]
    public async Task ANegativeAnswer_IsShownWithItsCode_AndNoData()
    {
        _upstream.NegativeTtl = 300;
        (await _web.V1Async(HttpMethod.Get, "lookup?name=missing.negative.example", session: await SessionAsync()))
            .Expect(HttpStatusCode.OK);

        JsonElement body = (await BrowseAsync(("name", "missing.negative.example"))).Expect(HttpStatusCode.OK).Json;

        JsonElement record = Assert.Single(body.GetProperty("records").EnumerateArray());
        Assert.True(record.GetProperty("negative").GetBoolean());
        Assert.Equal("nxDomain", record.GetProperty("rcode").GetString());
        Assert.Equal(JsonValueKind.Null, record.GetProperty("data").ValueKind);
    }

    [Theory]
    [InlineData(7, 3, new[] { 3, 3, 1 })]
    [InlineData(6, 3, new[] { 3, 3 })]
    [InlineData(2, 100, new[] { 2 })]
    [InlineData(1, 1, new[] { 1 })]
    public async Task Children_ArePagedInLabelOrder_AndTheLastPageHasNoCursor(int count, int limit, int[] sizes)
    {
        string parent = $"paged{count}x{limit}.example";
        string[] expected = [.. Enumerable.Range(0, count).Select(i => $"n{i:00}.{parent}")];
        foreach (string name in expected.Reverse())
            await CacheAsync(name, "198.51.100.4");

        List<string> seen = [];
        string? cursor = null;
        foreach (int size in sizes)
        {
            List<(string, string)> parameters = [("name", parent), ("limit", limit.ToString())];
            if (cursor is not null)
                parameters.Add(("cursor", cursor));

            JsonElement page = (await BrowseAsync([.. parameters])).Expect(HttpStatusCode.OK).Json;
            JsonElement[] children = [.. page.GetProperty("children").EnumerateArray()];
            Assert.Equal(size, children.Length);
            seen.AddRange(children.Select(static c => c.GetProperty("name").GetString() ?? ""));
            cursor = page.GetProperty("nextCursor").GetString();
        }

        Assert.Null(cursor);
        Assert.Equal(expected, seen);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DeletingAName_RemovesItAndEverythingBelow_AndNothingBeside(bool nameHasRecords)
    {
        string parent = nameHasRecords ? "held.deleted.example" : "bare.deleted.example";
        await CacheAsync("a." + parent, "198.51.100.5");
        await CacheAsync("deep.b." + parent, "198.51.100.6");
        await CacheAsync("c." + parent, "198.51.100.7");
        await CacheAsync("bb." + parent, "198.51.100.8");
        if (nameHasRecords)
            await CacheAsync("b." + parent, "198.51.100.12");

        (await DeleteAsync("B." + parent + ".")).Expect(HttpStatusCode.NoContent);

        Assert.Equal(["a." + parent, "bb." + parent, "c." + parent], await ChildrenAsync(parent));
        (await DeleteAsync("b." + parent)).Expect(HttpStatusCode.NotFound, "not-found");
        Assert.Equal(["a." + parent, "bb." + parent, "c." + parent], await ChildrenAsync(parent));

        (await DeleteAsync(parent)).Expect(HttpStatusCode.NoContent);
        Assert.Empty(await ChildrenAsync(parent));
    }

    [Fact]
    public async Task DeletingANameThatIsOnlyAPrefixOfAnother_LeavesTheOtherAlone()
    {
        await CacheAsync("example.prefix.example", "198.51.100.9");

        (await DeleteAsync("exam.prefix.example")).Expect(HttpStatusCode.NotFound, "not-found");

        Assert.Equal(["example.prefix.example"], await ChildrenAsync("prefix.example"));
    }

    [Fact]
    public async Task Flushing_EmptiesTheCache_AndSaysHowMuchWent()
    {
        await CacheAsync("www.flushed.example", "198.51.100.10");

        JsonElement flushed = (await _web.V1Async(HttpMethod.Post, "cache/flush", session: await SessionAsync()))
            .Expect(HttpStatusCode.OK).Json;
        JsonElement after = (await BrowseAsync()).Expect(HttpStatusCode.OK).Json;

        Assert.Equal(["removed"], flushed.EnumerateObject().Select(static field => field.Name));
        Assert.True(flushed.GetProperty("removed").GetInt64() >= 1);
        Assert.Equal(0, after.GetProperty("totalEntries").GetInt64());
        Assert.Empty(after.GetProperty("children").EnumerateArray());
    }

    [Theory]
    [InlineData("name=bad..name", HttpStatusCode.UnprocessableEntity, "validation-failed")]
    [InlineData("limit=0", HttpStatusCode.BadRequest, "bad-request")]
    [InlineData("limit=1001", HttpStatusCode.BadRequest, "bad-request")]
    [InlineData("limit=ten", HttpStatusCode.BadRequest, "bad-request")]
    [InlineData("cursor=%25%25", HttpStatusCode.BadRequest, "bad-request")]
    [InlineData("cursor=", HttpStatusCode.BadRequest, "bad-request")]
    [InlineData("name=a&name=b", HttpStatusCode.BadRequest, "bad-request")]
    public async Task ABadBrowse_IsRefused(string query, HttpStatusCode status, string code)
    {
        (await _web.V1Async(HttpMethod.Get, "cache?" + query, session: await SessionAsync())).Expect(status, code);
    }

    [Theory]
    [InlineData("")]
    [InlineData("name=")]
    [InlineData("name=.")]
    [InlineData("name=bad..name")]
    public async Task DeletingWithoutAName_OrTheRoot_IsAValidationFailure(string query)
    {
        V1Reply reply = await _web.V1Async(HttpMethod.Delete, "cache?" + query, session: await SessionAsync());

        reply.Expect(HttpStatusCode.UnprocessableEntity, "validation-failed");
        Assert.True(reply.Json.GetProperty("errors").TryGetProperty("name", out _), reply.ToString());
    }

    [Fact]
    public async Task ViewBrowses_ButDeletingAndFlushingNeedDelete()
    {
        await CacheAsync("www.locked-cache.example", "198.51.100.11");
        string session = await _web.ConsoleSignInAsync(await _web.CreateUserAsync("cache-viewer"));

        (await _web.V1Async(HttpMethod.Get, "cache?name=locked-cache.example", session: session))
            .Expect(HttpStatusCode.OK);
        AssertForbidden(await _web.V1Async(HttpMethod.Delete, "cache?name=www.locked-cache.example", session: session));
        AssertForbidden(await _web.V1Async(HttpMethod.Post, "cache/flush", session: session));
        Assert.Equal(["www.locked-cache.example"], await ChildrenAsync("locked-cache.example"));

        (_, string blind) = await _web.CreateApiTokenAsync(session, new { });
        JsonElement required = (await _web.V1WithTokenAsync(HttpMethod.Get, "cache", blind))
            .Expect(HttpStatusCode.Forbidden, "forbidden").Json.GetProperty("required");
        Assert.Equal("view", required.GetProperty("flag").GetString());
        (await _web.V1Async(HttpMethod.Post, "cache/flush")).Expect(HttpStatusCode.Unauthorized, "unauthenticated");
    }

    private Task<string> SessionAsync() => _web.AdminSessionAsync();

    /// <summary>Puts one A record in the cache by looking it up through this server.</summary>
    private async Task CacheAsync(string name, string address, uint ttl = 300)
    {
        _upstream.SetAddress(name, address, ttl);
        V1Reply reply = await _web.V1Async(
            HttpMethod.Get,
            "lookup?name=" + Uri.EscapeDataString(name),
            session: await SessionAsync()
        );
        JsonElement answer = reply.Expect(HttpStatusCode.OK).Json.GetProperty("answer");
        Assert.Equal(address, answer[0].GetProperty("data").GetString());
    }

    private async Task<V1Reply> BrowseAsync(params (string Name, string Value)[] parameters)
    {
        string path = "cache?" + LookupTests.QueryString(parameters);
        return await _web.V1Async(HttpMethod.Get, path, session: await SessionAsync());
    }

    private async Task<V1Reply> DeleteAsync(string name)
    {
        string path = "cache?name=" + Uri.EscapeDataString(name);
        return await _web.V1Async(HttpMethod.Delete, path, session: await SessionAsync());
    }

    private async Task<string[]> ChildrenAsync(string name)
    {
        JsonElement body = (await BrowseAsync(("name", name))).Expect(HttpStatusCode.OK).Json;
        JsonElement children = body.GetProperty("children");
        return [.. children.EnumerateArray().Select(static c => c.GetProperty("name").GetString() ?? "")];
    }

    private static void AssertForbidden(V1Reply reply)
    {
        reply.Expect(HttpStatusCode.Forbidden, "forbidden");
        JsonElement required = reply.Json.GetProperty("required");
        Assert.Equal("cache", required.GetProperty("section").GetString());
        Assert.Equal("delete", required.GetProperty("flag").GetString());
    }
}
