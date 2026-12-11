using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using DnsServerCore.Api;
using DnsServerCore.ApplicationCommon;
using DnsServerCore.Auth;
using DnsServerCore.Blocking;
using DnsServerCore.Dns;
using DnsServerCore.History;
using DnsServerCore.Tests.Auth;
using DnsServerCore.Tests.Blocking;
using DnsServerCore.Tests.Devices;
using DnsServerCore.Tests.EndToEnd;
using DnsServerCore.Tests.History;
using TechnitiumLibrary.Net.Dns;
using TechnitiumLibrary.Net.Dns.ResourceRecords;
using Xunit;

namespace DnsServerCore.Tests.Api;

/// <summary>
/// /api/v1/queries, /api/v1/stats, the stream's queries topic, and /settings/logging. Each test has a server of its
/// own, since they count what it has recorded. Most record queries straight into the history, and one sends real
/// ones through DNS.
/// </summary>
public sealed class QueryApiTests
{
    private static readonly TimeSpan ReplyTimeout = TimeSpan.FromSeconds(5);

    /// <summary>
    /// A query answered from a zone and one blocked by a rule are listed with their zone, their rule, the device
    /// that asked, and how long they took, and they count for that device and in the statistics.
    /// </summary>
    [Fact]
    public async Task RealQueries_AreListedWithTheirZoneRuleAndDevice_AndCounted()
    {
        await using WebServiceHarness web = await WebServiceHarness.StartAsync();
        string admin = await web.AdminSessionAsync();
        web.DnsServer.AuthZoneManager.CreatePrimaryZone("hist.test", false);
        // Blocking is asked only about names the server would resolve, and the harness's server refuses to.
        web.DnsServer.Recursion = DnsServerRecursion.Allow;
        web.DnsServer.EnableBlocking = true;
        var rule = new { action = "block", kind = "domain", value = "ads.example", comment = (string?)null };
        long ruleId = (await web.V1Async(HttpMethod.Post, "blocking/rules", rule, admin))
            .Expect(HttpStatusCode.Created).Json.GetProperty("id").GetInt64();

        await AskAsync(web, "Www.Hist.Test");
        await AskAsync(web, "x.ads.example");

        JsonElement[] items = [];
        await DnsRequest.WaitUntilAsync(
            async () =>
            {
                items = [.. (await ListAsync(web, "queries")).EnumerateArray()];
                return items.Length >= 2;
            },
            "both queries to be listed"
        );

        JsonElement blocked = items[0];
        Assert.Equal("x.ads.example", blocked.GetProperty("name").GetString());
        Assert.True(blocked.GetProperty("result").GetString() == "blocked", blocked.GetRawText());
        JsonElement by = blocked.GetProperty("blocked");
        Assert.Equal("rule", by.GetProperty("source").GetString());
        Assert.Equal(ruleId, by.GetProperty("ruleId").GetInt64());
        Assert.Equal("ads.example", by.GetProperty("rule").GetString());
        Assert.Equal("everyone", by.GetProperty("scope").GetProperty("type").GetString());
        Assert.Equal(JsonValueKind.Null, blocked.GetProperty("zone").ValueKind);

        JsonElement local = items[1];
        Assert.Equal("www.hist.test", local.GetProperty("name").GetString());
        Assert.Equal("local", local.GetProperty("result").GetString());
        Assert.Equal("hist.test", local.GetProperty("zone").GetString());
        Assert.Equal("A", local.GetProperty("type").GetString());
        Assert.Equal("nxDomain", local.GetProperty("rcode").GetString());
        Assert.Equal("udp", local.GetProperty("protocol").GetString());
        Assert.Equal("127.0.0.1", local.GetProperty("clientAddress").GetString());
        Assert.True(local.GetProperty("durationMs").GetDouble() > 0);
        Assert.Equal(JsonValueKind.Null, local.GetProperty("blocked").ValueKind);
        Assert.True(blocked.GetProperty("id").GetInt64() > local.GetProperty("id").GetInt64());

        // The server's own address is never a device.
        Assert.Equal(JsonValueKind.Null, local.GetProperty("device").ValueKind);

        JsonElement stats = (await web.V1Async(HttpMethod.Get, "stats", session: admin)).Expect(HttpStatusCode.OK).Json;
        JsonElement totals = stats.GetProperty("totals");
        Assert.Equal(2, totals.GetProperty("queries").GetInt64());
        Assert.Equal(1, totals.GetProperty("local").GetInt64());
        Assert.Equal(1, totals.GetProperty("blocked").GetInt64());
        Assert.Equal(0, totals.GetProperty("devices").GetInt64());

        JsonElement top = await ListAsync(web, "stats/top?kind=blockedDomains");
        Assert.Equal("x.ads.example", top[0].GetProperty("name").GetString());
        Assert.Equal(ruleId, top[0].GetProperty("blockedBy").GetProperty("ruleId").GetInt64());
    }

    /// <summary>A packet that is itself an answer gets no reply, and is listed as a dropped query.</summary>
    [Fact]
    public async Task ARealQueryTheServerDrops_IsListedAsDropped()
    {
        await using WebServiceHarness web = await WebServiceHarness.StartAsync();
        DnsDatagram answer = new(
            DnsRequest.RandomId(),
            true,
            DnsOpcode.StandardQuery,
            false,
            false,
            true,
            false,
            false,
            false,
            DnsResponseCode.NoError,
            [new DnsQuestionRecord("echo.test", DnsResourceRecordType.A, DnsClass.IN)]
        );

        DnsDatagram? reply = await LoopbackServer.SendUdpAsync(
            web.DnsServer.LocalEndPoints[0],
            answer,
            TimeSpan.FromMilliseconds(500)
        );
        Assert.Null(reply);

        JsonElement[] items = [];
        await DnsRequest.WaitUntilAsync(
            async () =>
            {
                items = [.. (await ListAsync(web, "queries")).EnumerateArray()];
                return items.Length >= 1;
            },
            "the dropped query to be listed"
        );

        JsonElement dropped = Assert.Single(items);
        Assert.Equal("echo.test", dropped.GetProperty("name").GetString());
        Assert.Equal("dropped", dropped.GetProperty("result").GetString());
        Assert.Equal(JsonValueKind.Null, dropped.GetProperty("rcode").ValueKind);
        Assert.Equal("udp", dropped.GetProperty("protocol").GetString());
        Assert.Equal("127.0.0.1", dropped.GetProperty("clientAddress").GetString());
        Assert.Equal(0, dropped.GetProperty("answer").GetArrayLength());
    }

    /// <summary>
    /// A query the server sent no answer to is listed with result dropped and no response code or answer, picked out
    /// or left out by the result filter, counted by result, exported, and sent on the stream. One the rate limit
    /// dropped is only counted.
    /// </summary>
    [Fact]
    public async Task ADroppedQuery_IsListedFilteredCountedExportedAndStreamed()
    {
        await using WebServiceHarness web = await WebServiceHarness.StartAsync();
        string admin = await web.AdminSessionAsync();
        QueryHistory history = History(web);
        await using EventStream stream = await EventStream.OpenAsync(web, admin, "queries&result=dropped");

        DateTime now = DateTime.UtcNow;
        Record(history, now, "192.0.2.1", "fine.test", DnsServerResponseType.Recursive);
        history.Record(QueryHistoryTests.Dropped(now, "192.0.2.1", "busy.test"));
        history.Record(QueryHistoryTests.Dropped(now, "192.0.2.1"));

        (string name, string data) = await stream.NextEventAsync();
        Assert.Equal("query", name);
        using (JsonDocument sent = JsonDocument.Parse(data))
        {
            Assert.Equal("busy.test", sent.RootElement.GetProperty("name").GetString());
            Assert.Equal("dropped", sent.RootElement.GetProperty("result").GetString());
            Assert.Equal(JsonValueKind.Null, sent.RootElement.GetProperty("rcode").ValueKind);
        }

        JsonElement items = await ListAsync(web, "queries");
        Assert.Equal(["busy.test", "fine.test"], Names(items));
        JsonElement dropped = items[0];
        Assert.Equal("dropped", dropped.GetProperty("result").GetString());
        Assert.Equal(JsonValueKind.Null, dropped.GetProperty("rcode").ValueKind);
        Assert.Equal(0, dropped.GetProperty("answer").GetArrayLength());
        Assert.Equal(JsonValueKind.Null, dropped.GetProperty("blocked").ValueKind);
        Assert.Equal(JsonValueKind.Null, dropped.GetProperty("via").ValueKind);
        Assert.Equal(7, dropped.GetProperty("durationMs").GetDouble());
        Assert.Equal("noError", items[1].GetProperty("rcode").GetString());

        Assert.Equal(["busy.test"], Names(await ListAsync(web, "queries?result=dropped")));
        Assert.Equal(["fine.test"], Names(await ListAsync(web, "queries?result=resolved")));
        Assert.Equal(["fine.test"], Names(await ListAsync(web, "queries?rcode=noError")));

        JsonElement counts = (await web.V1Async(HttpMethod.Get, "queries/counts?result=resolved", session: admin))
            .Expect(HttpStatusCode.OK).Json;
        Assert.Equal(2, counts.GetProperty("total").GetInt64());
        Assert.Equal(1, counts.GetProperty("byResult").GetProperty("dropped").GetInt64());
        Assert.Equal(1, counts.GetProperty("byResult").GetProperty("resolved").GetInt64());

        string[] lines = (await TextAsync(web, "queries/export?result=dropped", admin))
            .Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(2, lines.Length);
        Assert.EndsWith(",192.0.2.1,,busy.test,A,dropped,,udp,7,,,", lines[1], StringComparison.Ordinal);

        // The statistics count both drops.
        JsonElement stats = (await web.V1Async(HttpMethod.Get, "stats", session: admin))
            .Expect(HttpStatusCode.OK).Json;
        Assert.Equal(3, stats.GetProperty("totals").GetProperty("queries").GetInt64());
        Assert.Equal(2, stats.GetProperty("rcodes").GetProperty("dropped").GetInt64());
    }

    /// <summary>
    /// A resolved or cached query's <c>via</c> names its forwarder, or says the root servers answered, in the list
    /// and in the export.
    /// </summary>
    [Fact]
    public async Task Via_NamesTheForwarderOrTheRootServers_InTheListAndTheExport()
    {
        await using WebServiceHarness web = await WebServiceHarness.StartAsync();
        string admin = await web.AdminSessionAsync();
        QueryHistory history = History(web);
        DateTime now = DateTime.UtcNow;
        NameServerAddress forwarder = NameServerAddress.Parse("192.0.2.53", DnsTransportProtocol.Udp);

        history.Record(
            QueryHistoryTests.Query(
                now,
                "192.0.2.1",
                "forwarded.test",
                DnsServerResponseType.Recursive,
                source: forwarder
            )
        );
        history.Record(
            QueryHistoryTests.Query(
                now,
                "192.0.2.1",
                "root.test",
                DnsServerResponseType.Cached,
                source: AnswerSource.RootServers
            )
        );

        JsonElement items = await ListAsync(web, "queries");
        Assert.Equal(["root.test", "forwarded.test"], Names(items));
        JsonElement root = items[0].GetProperty("via");
        Assert.Equal("root", root.GetProperty("source").GetString());
        Assert.Equal(JsonValueKind.Null, root.GetProperty("forwarder").ValueKind);
        JsonElement forwarded = items[1].GetProperty("via");
        Assert.Equal("forwarder", forwarded.GetProperty("source").GetString());
        Assert.Equal("192.0.2.53", forwarded.GetProperty("forwarder").GetString());

        string[] lines = (await TextAsync(web, "queries/export", admin))
            .Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(3, lines.Length);
        Assert.EndsWith(",root.test,A,cached,noError,udp,3,,,root", lines[1], StringComparison.Ordinal);
        Assert.EndsWith(",forwarded.test,A,resolved,noError,udp,3,,,192.0.2.53", lines[2], StringComparison.Ordinal);
    }

    [Fact]
    public async Task ADevicesQueries_AreListedUnderIt_AndCountedForItToday()
    {
        const string address = "192.168.50.20";
        FakeArpSource arp = new();
        await using WebServiceHarness web = await WebServiceHarness.StartAsync(arp: arp);
        string admin = await web.AdminSessionAsync();
        arp.Set((address, "3c:22:fb:00:00:20"));
        await ((IApiHost)web.WebService).Devices.PollAsync(TestContext.Current.CancellationToken);

        QueryHistory history = History(web);
        DateTime now = DateTime.UtcNow;
        history.Record(QueryHistoryTests.Query(now, address, "a.test", DnsServerResponseType.Recursive));
        history.Record(QueryHistoryTests.Query(now, address, "b.test", DnsServerResponseType.Blocked));
        history.Record(QueryHistoryTests.Query(now, "192.0.2.9", "c.test", DnsServerResponseType.Recursive));

        JsonElement items = await ListAsync(web, "queries");
        Assert.Equal(JsonValueKind.Null, items[0].GetProperty("device").ValueKind);
        string deviceId = items[1].GetProperty("device").GetProperty("id").GetString() ?? "";
        Assert.Equal(["b.test", "a.test"], Names(await ListAsync(web, "queries?device=" + deviceId)));

        JsonElement device = (await web.V1Async(HttpMethod.Get, "devices/" + deviceId, session: admin))
            .Expect(HttpStatusCode.OK).Json;
        Assert.Equal(2, device.GetProperty("queriesToday").GetInt64());
        Assert.Equal(1, device.GetProperty("blockedToday").GetInt64());
        JsonElement listed = (await ListAsync(web, "devices")).EnumerateArray()
            .Single(item => item.GetProperty("id").GetString() == deviceId);
        Assert.Equal(2, listed.GetProperty("queriesToday").GetInt64());

        JsonElement stats = (await web.V1Async(HttpMethod.Get, "stats?device=" + deviceId, session: admin))
            .Expect(HttpStatusCode.OK).Json;
        Assert.Equal(2, stats.GetProperty("totals").GetProperty("queries").GetInt64());
        Assert.Equal(1, stats.GetProperty("totals").GetProperty("devices").GetInt64());

        JsonElement devices = await ListAsync(web, "stats/top?kind=devices");
        JsonElement top = Assert.Single(devices.EnumerateArray());
        Assert.Equal(deviceId, top.GetProperty("device").GetProperty("id").GetString());
        Assert.Equal(2, top.GetProperty("queries").GetInt64());
        Assert.Equal(1, top.GetProperty("blocked").GetInt64());
        Assert.Equal(["b.test"], Names(await ListAsync(web, "stats/top?kind=blockedDomains&device=" + deviceId)));
    }

    /// <summary>
    /// A device's counts for today start at the server's midnight: a query a minute before it is yesterday's, and one
    /// a minute after is today's, whatever UTC's date or the host's zone.
    /// </summary>
    [Fact]
    public async Task ADevicesCountsToday_StartAtTheServersMidnight()
    {
        const string address = "192.168.50.21";
        FakeArpSource arp = new();
        ZonedClock clock = new(TestZones.Eastern);
        await using WebServiceHarness web = await WebServiceHarness.StartAsync(arp: arp, clock: clock);
        string admin = await web.AdminSessionAsync();
        arp.Set((address, "3c:22:fb:00:00:21"));
        await ((IApiHost)web.WebService).Devices.PollAsync(TestContext.Current.CancellationToken);

        DateTime midnight = ServerDay.TodayStart(clock).UtcDateTime;
        QueryHistory history = History(web);
        Record(history, midnight.AddMinutes(-1), address, "yesterday.test", DnsServerResponseType.Blocked);
        Record(history, midnight.AddMinutes(-1), address, "yesterday.test", DnsServerResponseType.Recursive);
        Record(history, midnight.AddMinutes(1), address, "today.test", DnsServerResponseType.Recursive);

        string deviceId = (await ListAsync(web, "queries"))[0].GetProperty("device").GetProperty("id").GetString()
            ?? "";
        JsonElement device = (await web.V1Async(HttpMethod.Get, "devices/" + deviceId, session: admin))
            .Expect(HttpStatusCode.OK).Json;
        Assert.Equal(1, device.GetProperty("queriesToday").GetInt64());
        Assert.Equal(0, device.GetProperty("blockedToday").GetInt64());
    }

    /// <summary>
    /// <c>days</c> asks for the server's last days with today the last, and says the span it counted. Day buckets
    /// are the server's days, dated, across the 23-hour day the clocks go forward. <c>/system</c> says the date.
    /// </summary>
    [Fact]
    public async Task Stats_CountTheServersDays()
    {
        ZonedClock clock = new(TestZones.Eastern);
        await using WebServiceHarness web = await WebServiceHarness.StartAsync(clock: clock);
        string admin = await web.AdminSessionAsync();
        QueryHistory history = History(web);

        DateOnly today = ServerDay.Today(clock);
        DateTime midnight = ServerDay.TodayStart(clock).UtcDateTime;
        DateTime tomorrow = ServerDay.StartOf(today.AddDays(1), TestZones.Eastern).UtcDateTime;
        Record(history, midnight.AddMinutes(-1), "192.0.2.1", "yesterday.test", DnsServerResponseType.Recursive);
        Record(history, midnight.AddMinutes(1), "192.0.2.1", "today.test", DnsServerResponseType.Recursive);

        JsonElement system = (await web.V1Async(HttpMethod.Get, "system", session: admin))
            .Expect(HttpStatusCode.OK).Json;
        Assert.Equal(
            today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            system.GetProperty("today").GetString()
        );

        JsonElement day = (await web.V1Async(HttpMethod.Get, "stats?days=1", session: admin))
            .Expect(HttpStatusCode.OK).Json;
        Assert.Equal(midnight, day.GetProperty("from").GetDateTime().ToUniversalTime());
        Assert.Equal(tomorrow, day.GetProperty("to").GetDateTime().ToUniversalTime());
        Assert.Equal(1, day.GetProperty("totals").GetProperty("queries").GetInt64());
        Assert.Equal(1, day.GetProperty("previous").GetProperty("totals").GetProperty("queries").GetInt64());
        Assert.Equal(JsonValueKind.Null, day.GetProperty("buckets")[0].GetProperty("date").ValueKind);

        Assert.Equal(["today.test"], Names(await ListAsync(web, "stats/top?kind=domains&days=1")));
        JsonElement seen = (await web.V1Async(HttpMethod.Get, "stats/domains/yesterday.test?days=1", session: admin))
            .Expect(HttpStatusCode.OK).Json;
        Assert.Equal(0, seen.GetProperty("queries").GetInt64());
        JsonElement twoDays = (await web.V1Async(HttpMethod.Get, "stats/domains/yesterday.test?days=2", session: admin))
            .Expect(HttpStatusCode.OK).Json;
        Assert.Equal(1, twoDays.GetProperty("queries").GetInt64());

        DateTime springForward = new(2026, 3, 8, 5, 0, 0, DateTimeKind.Utc);
        DateTime nextMidnight = new(2026, 3, 9, 4, 0, 0, DateTimeKind.Utc);
        Record(history, springForward.AddMinutes(-1), "192.0.2.1", "a.test", DnsServerResponseType.Recursive);
        Record(history, springForward.AddMinutes(1), "192.0.2.1", "b.test", DnsServerResponseType.Recursive);
        Record(history, nextMidnight.AddMinutes(-1), "192.0.2.1", "c.test", DnsServerResponseType.Recursive);
        Record(history, nextMidnight.AddMinutes(1), "192.0.2.1", "d.test", DnsServerResponseType.Recursive);

        string span = "from=" + Uri.EscapeDataString(ApiJson.FormatTimestamp(springForward.AddDays(-1)))
            + "&to=" + Uri.EscapeDataString(ApiJson.FormatTimestamp(nextMidnight.AddDays(1)));
        JsonElement days = (await web.V1Async(HttpMethod.Get, "stats?bucket=1d&" + span, session: admin))
            .Expect(HttpStatusCode.OK).Json;
        JsonElement[] buckets = [.. days.GetProperty("buckets").EnumerateArray()];
        Assert.Equal(
            [springForward.AddDays(-1), springForward, nextMidnight],
            buckets.Select(static b => b.GetProperty("start").GetDateTime().ToUniversalTime())
        );
        Assert.Equal(
            ["2026-03-07", "2026-03-08", "2026-03-09"],
            buckets.Select(static b => b.GetProperty("date").GetString())
        );
        Assert.Equal(
            [1L, 2L, 1L],
            buckets.Select(static b => b.GetProperty("local").GetInt64() + b.GetProperty("resolved").GetInt64())
        );

        // Ten years of days is allowed, though daylight-saving changes may make it an hour more than 3650 * 24 hours.
        (await web.V1Async(HttpMethod.Get, "stats?bucket=1d&days=3650", session: admin)).Expect(HttpStatusCode.OK);

        string from = Uri.EscapeDataString(ApiJson.FormatTimestamp(midnight));
        foreach (string bad in (string[])
            [
                "stats?days=0",
                "stats?days=3651",
                "stats?days=one",
                "stats?days=-1",
                "stats?days=1&days=2",
                "stats?days=1&from=" + from,
                "stats?days=1&to=" + from,
                "stats/top?kind=domains&days=0",
                "stats/domains/a.test?days=1&from=" + from,
            ])
        {
            (await web.V1Async(HttpMethod.Get, bad, session: admin)).Expect(HttpStatusCode.BadRequest, "bad-request");
        }
    }

    [Fact]
    public async Task TheList_PagesByCursor_FiltersAsAsked_AndCountsByResult()
    {
        await using WebServiceHarness web = await WebServiceHarness.StartAsync();
        string admin = await web.AdminSessionAsync();
        DateTime start = DateTime.UtcNow.AddMinutes(-10);
        QueryHistory history = History(web);
        BlockingVerdict byList = new(true, BlockingSource.List, null, 42, "||ads.test^");

        history.Record(QueryHistoryTests.Query(start, "192.0.2.1", "one.example.com", DnsServerResponseType.Recursive));
        Record(history, start.AddSeconds(1), "192.0.2.1", "two.example.com", DnsServerResponseType.Cached);
        Record(history, start.AddSeconds(2), "192.0.2.2", "x.ads.test", DnsServerResponseType.Blocked, blocked: byList);
        history.Record(
            QueryHistoryTests.Query(
                start.AddSeconds(3),
                "192.0.2.2",
                "failed.test",
                DnsServerResponseType.Recursive,
                DnsResponseCode.ServerFailure,
                DnsResourceRecordType.AAAA,
                DnsTransportProtocol.Tls,
                answer: "192.0.2.99"
            )
        );

        JsonElement first = (await web.V1Async(HttpMethod.Get, "queries?limit=3", session: admin))
            .Expect(HttpStatusCode.OK).Json;
        Assert.Equal(
            ["failed.test", "x.ads.test", "two.example.com"],
            Names(first.GetProperty("items"))
        );
        string cursor = first.GetProperty("nextCursor").GetString() ?? "";
        JsonElement second = (await web.V1Async(HttpMethod.Get, "queries?limit=3&cursor=" + cursor, session: admin))
            .Expect(HttpStatusCode.OK).Json;
        Assert.Equal(["one.example.com"], Names(second.GetProperty("items")));
        Assert.Equal(JsonValueKind.Null, second.GetProperty("nextCursor").ValueKind);

        // The list a block came from has since gone, so the entry says which line matched and no list name.
        JsonElement blocked = first.GetProperty("items")[1].GetProperty("blocked");
        Assert.Equal("list", blocked.GetProperty("source").GetString());
        Assert.Equal(42, blocked.GetProperty("listId").GetInt64());
        Assert.Equal(JsonValueKind.Null, blocked.GetProperty("listName").ValueKind);
        Assert.Equal("||ads.test^", blocked.GetProperty("rule").GetString());

        JsonElement answered = first.GetProperty("items")[0];
        Assert.Equal("192.0.2.99", answered.GetProperty("answer")[0].GetProperty("data").GetString());
        Assert.Equal(3, answered.GetProperty("durationMs").GetDouble());
        Assert.Equal(JsonValueKind.Null, answered.GetProperty("device").ValueKind);

        Assert.Equal(
            ["two.example.com", "one.example.com"],
            Names(await ListAsync(web, "queries?domain=EXAMPLE.com."))
        );
        Assert.Equal(["x.ads.test"], Names(await ListAsync(web, "queries?result=blocked")));
        Assert.Equal(["failed.test"], Names(await ListAsync(web, "queries?type=aaaa")));
        Assert.Equal(["failed.test"], Names(await ListAsync(web, "queries?rcode=serverFailure")));
        Assert.Equal(["failed.test"], Names(await ListAsync(web, "queries?protocol=tls")));
        string from = Uri.EscapeDataString(ApiJson.FormatTimestamp(start.AddSeconds(1)));
        string to = Uri.EscapeDataString(ApiJson.FormatTimestamp(start.AddSeconds(3)));
        Assert.Equal(
            ["x.ads.test", "two.example.com"],
            Names(await ListAsync(web, "queries?from=" + from + "&to=" + to))
        );

        JsonElement counts = (await web.V1Async(HttpMethod.Get, "queries/counts?result=blocked", session: admin))
            .Expect(HttpStatusCode.OK).Json;
        Assert.Equal(4, counts.GetProperty("total").GetInt64());
        JsonElement byResult = counts.GetProperty("byResult");
        Assert.Equal(1, byResult.GetProperty("blocked").GetInt64());
        Assert.Equal(2, byResult.GetProperty("resolved").GetInt64());
        Assert.Equal(1, byResult.GetProperty("cached").GetInt64());
        Assert.Equal(0, byResult.GetProperty("local").GetInt64());
        Assert.Equal(0, byResult.GetProperty("dropped").GetInt64());

        foreach (string bad in (string[])
            [
                "queries?result=maybe", "queries?type=,", "queries?rcode=dropped", "queries?protocol=carrier-pigeon",
                "queries?from=yesterday", "queries?domain=bad..name", "queries?cursor=abc", "queries?limit=0",
                "queries/counts?result=maybe",
            ])
        {
            (await web.V1Async(HttpMethod.Get, bad, session: admin)).Expect(HttpStatusCode.BadRequest, "bad-request");
        }

        // The export is the same rows as CSV.
        string csv = await TextAsync(web, "queries/export?result=resolved", admin);
        string[] lines = csv.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal("at,client,device,name,type,result,rcode,protocol,durationMs,answer,blockedBy,via", lines[0]);
        Assert.Equal(3, lines.Length);
        Assert.EndsWith(
            ",192.0.2.2,,failed.test,AAAA,resolved,serverFailure,tls,3,192.0.2.99,,",
            lines[1],
            StringComparison.Ordinal
        );
        Assert.Contains(",one.example.com,A,resolved,noError,udp,3,,", lines[2], StringComparison.Ordinal);

        (await web.V1Async(HttpMethod.Delete, "queries", session: admin)).Expect(HttpStatusCode.NoContent);
        Assert.Equal(0, (await ListAsync(web, "queries")).GetArrayLength());
    }

    /// <summary>
    /// A name answered locally, and the zone the list should give it: a name no domain name check would pass gets
    /// none, even under a zone this server holds.
    /// </summary>
    public static TheoryData<string, string?> LocalNames =>
        new()
        {
            { "<img src=x>\"a,b\".test", null },
            { "a..b.test", null },
            { new string('a', 64) + ".hist.test", null },
            { string.Join('.', Enumerable.Repeat(new string('b', 60), 5)) + ".hist.test", null },
            { "bad name.hist.test", null },
            { "www.hist.test", "hist.test" },
            { "hist.test", "hist.test" },
            { "www.other.test", null },
        };

    /// <summary>
    /// A locally answered query whose name isn't a valid domain name lists, exports, and groups like any other, with
    /// no zone, rather than failing every page it falls on.
    /// </summary>
    [Theory]
    [MemberData(nameof(LocalNames))]
    public async Task ALocalQuery_ListsExportsAndGroups_WithItsZoneOnlyWhenTheNameIsValid(string name, string? zone)
    {
        await using WebServiceHarness web = await WebServiceHarness.StartAsync();
        string admin = await web.AdminSessionAsync();
        web.DnsServer.AuthZoneManager.CreatePrimaryZone("hist.test", false);
        DateTime at = DateTime.UtcNow.AddMinutes(-1);
        History(web).Record(
            QueryHistoryTests.Query(
                at,
                "192.0.2.1",
                name,
                DnsServerResponseType.Authoritative,
                DnsResponseCode.FormatError,
                validateName: false
            )
        );
        Record(History(web), at.AddSeconds(1), "192.0.2.1", "after.test", DnsServerResponseType.Recursive);

        JsonElement items = await ListAsync(web, "queries");
        Assert.Equal(["after.test", name.ToLowerInvariant()], Names(items));
        JsonElement local = items[1];
        Assert.Equal("local", local.GetProperty("result").GetString());
        Assert.Equal(zone, local.GetProperty("zone").GetString());

        string csv = await TextAsync(web, "queries/export", admin);
        Assert.Equal(3, csv.Split("\r\n", StringSplitOptions.RemoveEmptyEntries).Length);

        Assert.Contains(name.ToLowerInvariant(), Names(await ListAsync(web, "queries/domains")));
    }

    /// <summary>
    /// /queries/domains lists each name the filtered queries asked for once, with its counts and newest block, pages
    /// by cursor, and exports the same rows as CSV, where a hostile name can't become a formula or break a row.
    /// </summary>
    [Fact]
    public async Task TheDomainsList_GroupsTheFilteredQueries_PagesByCursor_AndExports()
    {
        await using WebServiceHarness web = await WebServiceHarness.StartAsync();
        string admin = await web.AdminSessionAsync();
        DateTime start = DateTime.UtcNow.AddMinutes(-10);
        start = start.AddTicks(-(start.Ticks % TimeSpan.TicksPerMillisecond));
        QueryHistory history = History(web);
        BlockingVerdict byList = new(true, BlockingSource.List, null, 42, "||ads.test^");
        const string hostile = "=cmd|' /c calc'!a1,\"x\".test";

        Record(history, start, "192.0.2.1", "a.test", DnsServerResponseType.Recursive);
        Record(history, start.AddSeconds(1), "192.0.2.2", "a.test", DnsServerResponseType.Blocked, blocked: byList);
        Record(history, start.AddSeconds(2), "192.0.2.1", "a.test", DnsServerResponseType.Recursive);
        Record(history, start.AddSeconds(3), "192.0.2.1", "b.test", DnsServerResponseType.Cached);
        history.Record(
            QueryHistoryTests.Query(
                start.AddSeconds(4),
                "192.0.2.3",
                hostile,
                DnsServerResponseType.Recursive,
                validateName: false
            )
        );

        JsonElement all = (await web.V1Async(HttpMethod.Get, "queries/domains", session: admin))
            .Expect(HttpStatusCode.OK).Json;
        Assert.Equal(["a.test", hostile, "b.test"], Names(all.GetProperty("items")));
        Assert.Equal(JsonValueKind.Null, all.GetProperty("nextCursor").ValueKind);

        JsonElement a = all.GetProperty("items")[0];
        Assert.Equal(3, a.GetProperty("queries").GetInt64());
        Assert.Equal(2, a.GetProperty("devices").GetInt64());
        Assert.Equal(start, a.GetProperty("firstAt").GetDateTime().ToUniversalTime());
        Assert.Equal(start.AddSeconds(2), a.GetProperty("lastAt").GetDateTime().ToUniversalTime());
        JsonElement byResult = a.GetProperty("byResult");
        Assert.Equal(1, byResult.GetProperty("blocked").GetInt64());
        Assert.Equal(2, byResult.GetProperty("resolved").GetInt64());
        Assert.Equal(0, byResult.GetProperty("cached").GetInt64());
        Assert.Equal(0, byResult.GetProperty("local").GetInt64());
        Assert.Equal(0, byResult.GetProperty("dropped").GetInt64());
        JsonElement blocked = a.GetProperty("blocked");
        Assert.Equal("list", blocked.GetProperty("source").GetString());
        Assert.Equal(42, blocked.GetProperty("listId").GetInt64());
        Assert.Equal(JsonValueKind.Null, blocked.GetProperty("listName").ValueKind);
        Assert.Equal("||ads.test^", blocked.GetProperty("rule").GetString());
        Assert.Equal(JsonValueKind.Null, all.GetProperty("items")[2].GetProperty("blocked").ValueKind);

        List<string?> paged = [];
        string? cursor = null;
        do
        {
            string path = "queries/domains?limit=2" + (cursor is null ? "" : "&cursor=" + cursor);
            JsonElement page = (await web.V1Async(HttpMethod.Get, path, session: admin)).Expect(HttpStatusCode.OK).Json;
            paged.AddRange(Names(page.GetProperty("items")));
            cursor = page.GetProperty("nextCursor").GetString();
        }
        while (cursor is not null);

        Assert.Equal(["a.test", hostile, "b.test"], paged);

        JsonElement onlyBlocked = await ListAsync(web, "queries/domains?result=blocked");
        Assert.Equal(["a.test"], Names(onlyBlocked));
        Assert.Equal(1, onlyBlocked[0].GetProperty("queries").GetInt64());
        Assert.Equal(["a.test"], Names(await ListAsync(web, "queries/domains?domain=A.TEST.")));
        Assert.Equal(["b.test"], Names(await ListAsync(web, "queries/domains?result=cached&domain=test")));

        string[] lines = (await TextAsync(web, "queries/domains/export", admin))
            .Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(
            [
                "name,queries,devices,firstAt,lastAt,blocked,resolved,cached,local,dropped,blockedBy",
                "a.test,3,2," + ApiJson.FormatTimestamp(start) + "," + ApiJson.FormatTimestamp(start.AddSeconds(2))
                    + ",1,2,0,0,0,||ads.test^",
                "\"'=cmd|' /c calc'!a1,\"\"x\"\".test\",1,1," + ApiJson.FormatTimestamp(start.AddSeconds(4)) + ","
                    + ApiJson.FormatTimestamp(start.AddSeconds(4)) + ",0,1,0,0,0,",
                "b.test,1,1," + ApiJson.FormatTimestamp(start.AddSeconds(3)) + ","
                    + ApiJson.FormatTimestamp(start.AddSeconds(3)) + ",0,0,1,0,0,",
            ],
            lines
        );
        Assert.Equal(
            ["name,queries,devices,firstAt,lastAt,blocked,resolved,cached,local,dropped,blockedBy"],
            (await TextAsync(web, "queries/domains/export?domain=nothing.test", admin))
                .Split("\r\n", StringSplitOptions.RemoveEmptyEntries)
        );
    }

    /// <summary>
    /// The names list and its export refuse each filter /queries refuses, and the list refuses a page size /queries
    /// refuses and a cursor it didn't give: one that isn't base64url, or that holds no id, a zero id or count, or a
    /// negative one.
    /// </summary>
    [Fact]
    public async Task TheDomainsList_RefusesWhatTheQueryListRefuses()
    {
        await using WebServiceHarness web = await WebServiceHarness.StartAsync();
        string admin = await web.AdminSessionAsync();
        Record(History(web), DateTime.UtcNow, "192.0.2.1", "a.test", DnsServerResponseType.Recursive);

        foreach (string filter in (string[])
            [
                "result=maybe", "type=,", "rcode=dropped", "protocol=carrier-pigeon", "from=yesterday",
                "to=tomorrow", "domain=bad..name", "result=blocked&result=cached",
            ])
        {
            foreach (string path in (string[])["queries", "queries/domains", "queries/domains/export"])
            {
                (await web.V1Async(HttpMethod.Get, path + "?" + filter, session: admin))
                    .Expect(HttpStatusCode.BadRequest, "bad-request");
            }
        }

        foreach (string paging in (string[])["limit=0", "limit=1001", "limit=ten", "limit=1&limit=2"])
        {
            (await web.V1Async(HttpMethod.Get, "queries?" + paging, session: admin))
                .Expect(HttpStatusCode.BadRequest, "bad-request");
            (await web.V1Async(HttpMethod.Get, "queries/domains?" + paging, session: admin))
                .Expect(HttpStatusCode.BadRequest, "bad-request");
        }

        // "abc" decodes to bytes that aren't a cursor, then: 0.1.a.test, 1.0.a.test, 1.1, and -1.1.a.
        foreach (string cursor in (string[])
            ["abc", "%21%21", "MC4xLmEudGVzdA", "MS4wLmEudGVzdA", "MS4x", "LTEuMS5h", "a&cursor=b"])
        {
            (await web.V1Async(HttpMethod.Get, "queries/domains?cursor=" + cursor, session: admin))
                .Expect(HttpStatusCode.BadRequest, "bad-request");
        }
    }

    /// <summary>A names cursor gives back what it was made from, whatever the name holds.</summary>
    [Theory]
    [InlineData(1L, 1L, "")]
    [InlineData(7L, 3L, "a.test")]
    [InlineData(long.MaxValue, 999L, "deep.sub.example.com")]
    [InlineData(12L, 2L, "=x,\"y\".test")]
    [InlineData(12L, 2L, "ünï.test")]
    public void ANamesCursor_RoundTrips(long lastId, long queries, string name)
    {
        string text = QueryEndpoints.DomainCursor(new QueryDomainCursor(lastId, queries, name));

        Assert.True(QueryEndpoints.TryReadDomainCursor(text, out QueryDomainCursor read));
        Assert.Equal(new QueryDomainCursor(lastId, queries, name), read);
        Assert.Equal(Uri.EscapeDataString(text), text);
    }

    [Fact]
    public async Task Stats_BucketTheCounts_NameTheLeaders_AndCompareWithTheSpanBefore()
    {
        await using WebServiceHarness web = await WebServiceHarness.StartAsync();
        string admin = await web.AdminSessionAsync();
        QueryHistory history = History(web);
        DateTime hour = new(2026, 3, 1, 12, 0, 0, DateTimeKind.Utc);

        Record(history, hour.AddHours(-1), "192.0.2.1", "before.test", DnsServerResponseType.Recursive);
        Record(history, hour.AddMinutes(1), "192.0.2.1", "a.test", DnsServerResponseType.Authoritative);
        Record(history, hour.AddMinutes(2), "192.0.2.1", "a.test", DnsServerResponseType.Cached);
        Record(
            history,
            hour.AddMinutes(20),
            "192.0.2.2",
            "b.test",
            DnsServerResponseType.Blocked,
            DnsResponseCode.NxDomain
        );

        string range = "from=" + Uri.EscapeDataString(ApiJson.FormatTimestamp(hour))
            + "&to=" + Uri.EscapeDataString(ApiJson.FormatTimestamp(hour.AddHours(1)));

        JsonElement stats = (await web.V1Async(HttpMethod.Get, "stats?" + range, session: admin))
            .Expect(HttpStatusCode.OK).Json;
        JsonElement[] buckets = [.. stats.GetProperty("buckets").EnumerateArray()];
        Assert.Equal(4, buckets.Length);
        Assert.Equal(hour.AddMinutes(15), buckets[1].GetProperty("start").GetDateTime().ToUniversalTime());
        Assert.Equal(1, buckets[0].GetProperty("local").GetInt64());
        Assert.Equal(1, buckets[0].GetProperty("cached").GetInt64());
        Assert.Equal(1, buckets[1].GetProperty("blocked").GetInt64());
        Assert.Equal(3, stats.GetProperty("totals").GetProperty("queries").GetInt64());
        Assert.Equal(2, stats.GetProperty("rcodes").GetProperty("noError").GetInt64());
        Assert.Equal(1, stats.GetProperty("rcodes").GetProperty("nxDomain").GetInt64());
        JsonElement previous = stats.GetProperty("previous").GetProperty("totals");
        Assert.Equal(1, previous.GetProperty("queries").GetInt64());
        Assert.Equal(1, previous.GetProperty("resolved").GetInt64());

        JsonElement hourly = (await web.V1Async(HttpMethod.Get, "stats?bucket=1h&" + range, session: admin))
            .Expect(HttpStatusCode.OK).Json;
        Assert.Equal(1, hourly.GetProperty("buckets").GetArrayLength());

        JsonElement domains = await ListAsync(web, "stats/top?kind=domains&limit=1&" + range);
        Assert.Equal(1, domains.GetArrayLength());
        Assert.Equal("a.test", domains[0].GetProperty("name").GetString());
        Assert.Equal(2, domains[0].GetProperty("queries").GetInt64());
        Assert.Equal(0, domains[0].GetProperty("blocked").GetInt64());

        JsonElement name = (await web.V1Async(HttpMethod.Get, "stats/domains/A.Test?" + range, session: admin))
            .Expect(HttpStatusCode.OK).Json;
        Assert.Equal(2, name.GetProperty("queries").GetInt64());
        Assert.Equal(1, name.GetProperty("devices").GetInt64());
        Assert.Equal(0, name.GetProperty("blocked").GetInt64());

        string week = Uri.EscapeDataString(ApiJson.FormatTimestamp(hour.AddDays(8)));
        foreach (string bad in (string[])
            [
                "stats?bucket=5m&" + range,
                "stats?bucket=15m&from=" + Uri.EscapeDataString(ApiJson.FormatTimestamp(hour)) + "&to=" + week,
                "stats?from=" + week + "&to=" + Uri.EscapeDataString(ApiJson.FormatTimestamp(hour)),
                "stats/top?kind=weather&" + range,
                "stats/top?kind=devices&device=x&" + range,
                "stats/top?kind=domains&limit=101&" + range,
                "stats/domains/bad..name?" + range,
            ])
        {
            (await web.V1Async(HttpMethod.Get, bad, session: admin)).Expect(HttpStatusCode.BadRequest, "bad-request");
        }

        (await web.V1Async(HttpMethod.Delete, "stats", session: admin)).Expect(HttpStatusCode.NoContent);
        JsonElement emptied = (await web.V1Async(HttpMethod.Get, "stats?" + range, session: admin))
            .Expect(HttpStatusCode.OK).Json;
        Assert.Equal(0, emptied.GetProperty("totals").GetProperty("queries").GetInt64());
    }

    [Fact]
    public async Task TheQueriesTopic_SendsEachQueryTheFilterMatches_AsTheListWould()
    {
        await using WebServiceHarness web = await WebServiceHarness.StartAsync();
        string admin = await web.AdminSessionAsync();
        QueryHistory history = History(web);
        const string topics = "queries&result=blocked&domain=ads.test";
        await using EventStream stream = await EventStream.OpenAsync(web, admin, topics);

        DateTime now = DateTime.UtcNow;
        history.Record(QueryHistoryTests.Query(now, "192.0.2.1", "fine.test", DnsServerResponseType.Recursive));
        history.Record(QueryHistoryTests.Query(now, "192.0.2.1", "other.test", DnsServerResponseType.Blocked));
        history.Record(QueryHistoryTests.Query(now, "192.0.2.1", "x.ads.test", DnsServerResponseType.Blocked));

        (string name, string data) = await stream.NextEventAsync();
        Assert.Equal("query", name);
        using JsonDocument sent = JsonDocument.Parse(data);
        Assert.Equal("x.ads.test", sent.RootElement.GetProperty("name").GetString());
        Assert.Equal("blocked", sent.RootElement.GetProperty("result").GetString());

        JsonElement listed = (await ListAsync(web, "queries?domain=ads.test"))[0];
        Assert.Equal(listed.GetProperty("id").GetInt64(), sent.RootElement.GetProperty("id").GetInt64());
        Assert.Equal(listed.GetProperty("id").GetRawText(), stream.LastId);

        (await web.V1Async(HttpMethod.Get, "events?topics=queries&result=maybe", session: admin))
            .Expect(HttpStatusCode.BadRequest, "bad-request");
    }

    /// <summary>
    /// A browser that reconnects sends the id of the last query it saw. It gets the ones it missed that its filter
    /// matches, oldest first, then new ones as they come, each once.
    /// </summary>
    [Fact]
    public async Task AReconnectingStream_GetsTheQueriesItMissed_ThenNewOnes()
    {
        await using WebServiceHarness web = await WebServiceHarness.StartAsync();
        string admin = await web.AdminSessionAsync();
        QueryHistory history = History(web);
        DateTime now = DateTime.UtcNow;

        Record(history, now, "192.0.2.1", "seen.test", DnsServerResponseType.Blocked);
        Record(history, now, "192.0.2.1", "missed-one.test", DnsServerResponseType.Blocked);
        Record(history, now, "192.0.2.1", "not-blocked.test", DnsServerResponseType.Recursive);
        Record(history, now, "192.0.2.1", "missed-two.test", DnsServerResponseType.Blocked);
        long seen = (await ListAsync(web, "queries?domain=seen.test"))[0].GetProperty("id").GetInt64();

        await using EventStream stream = await EventStream.OpenAsync(
            web,
            admin,
            "queries&result=blocked",
            seen.ToString(System.Globalization.CultureInfo.InvariantCulture)
        );
        Record(history, DateTime.UtcNow, "192.0.2.1", "new.test", DnsServerResponseType.Blocked);

        List<string?> names = [];
        for (int i = 0; i < 3; i++)
        {
            (string name, string data) = await stream.NextEventAsync();
            Assert.Equal("query", name);
            using JsonDocument sent = JsonDocument.Parse(data);
            names.Add(sent.RootElement.GetProperty("name").GetString());
        }

        Assert.Equal(["missed-one.test", "missed-two.test", "new.test"], names);

        // A stream that names nothing it saw is sent nothing old.
        await using EventStream fresh = await EventStream.OpenAsync(web, admin, "queries");
        Record(history, DateTime.UtcNow, "192.0.2.1", "after.test", DnsServerResponseType.Recursive);
        (string _, string first) = await fresh.NextEventAsync();
        Assert.Contains("after.test", first, StringComparison.Ordinal);
    }

    /// <summary>
    /// A stream holds a thousand events for a client that isn't reading. Past that it drops them, and says when the
    /// dropping began, once, so the client can read the list again.
    /// </summary>
    [Fact]
    public async Task AStreamThatFallsBehind_DropsEvents_AndSaysSoOnce()
    {
        await using WebServiceHarness web = await WebServiceHarness.StartAsync();
        await web.AdminSessionAsync();
        UserSession caller = web.AuthManager.Sessions.First(
            static session => (session.Type == UserSessionType.Web) && (session.User?.Username == "admin")
        );
        QueryHistory history = History(web);
        QueryFilter everything = new(null, null, null, null, null, null, null, null);
        using EventSubscription stream = ((IApiHost)web.WebService).Events.Subscribe(caller, false, false, everything);

        DateTime before = DateTime.UtcNow;
        for (int i = 0; i < EventSubscription.Capacity; i++)
            Record(history, before, "192.0.2.1", "kept.test", DnsServerResponseType.Recursive);

        Assert.Null(stream.TakeGap());

        Record(history, DateTime.UtcNow, "192.0.2.1", "dropped.test", DnsServerResponseType.Recursive);
        Record(history, DateTime.UtcNow, "192.0.2.1", "dropped.test", DnsServerResponseType.Recursive);

        DateTime since = Assert.NotNull(stream.TakeGap());
        Assert.InRange(since, before, DateTime.UtcNow);
        Assert.Null(stream.TakeGap());

        int waiting = 0;
        while (stream.Events.TryRead(out StreamEvent kept))
        {
            Assert.Equal("query", kept.Name);
            Assert.Equal((waiting + 1).ToString(System.Globalization.CultureInfo.InvariantCulture), kept.Id);
            waiting++;
        }

        Assert.Equal(EventSubscription.Capacity, waiting);
    }

    [Fact]
    public async Task QueriesNeedLogs_AndStatsNeedDashboard()
    {
        await using WebServiceHarness web = await WebServiceHarness.StartAsync();
        string admin = await web.AdminSessionAsync();
        (_, string viewer) = await web.CreateApiTokenAsync(
            admin,
            new { logs = WebServiceHarness.Flags(view: true), dashboard = WebServiceHarness.Flags(view: true) },
            "history viewer"
        );
        (_, string stranger) = await web.CreateApiTokenAsync(
            admin,
            new { zones = WebServiceHarness.Flags(view: true) },
            "no history"
        );

        (await web.V1WithTokenAsync(HttpMethod.Get, "queries", viewer)).Expect(HttpStatusCode.OK);
        (await web.V1WithTokenAsync(HttpMethod.Get, "queries/domains", viewer)).Expect(HttpStatusCode.OK);
        (await web.V1WithTokenAsync(HttpMethod.Get, "stats", viewer)).Expect(HttpStatusCode.OK);
        foreach (string path in (string[])["queries", "stats"])
        {
            (await web.V1WithTokenAsync(HttpMethod.Delete, path, viewer))
                .Expect(HttpStatusCode.Forbidden, "forbidden");
        }

        foreach (string path in (string[])
            [
                "queries", "queries/counts", "queries/export", "queries/domains", "queries/domains/export", "stats",
                "stats/top?kind=domains", "events?topics=queries",
            ])
        {
            (await web.V1WithTokenAsync(HttpMethod.Get, path, stranger)).Expect(HttpStatusCode.Forbidden, "forbidden");
        }
    }

    [Fact]
    public async Task LoggingSettings_SayWhatHistoryKeeps_AndApplyToQueriesFromThenOn()
    {
        await using WebServiceHarness web = await WebServiceHarness.StartAsync();
        string admin = await web.AdminSessionAsync();
        QueryHistory history = History(web);

        JsonElement before = await SettingsCalls.GetAsync(web, "logging");
        JsonElement queryHistory = before.GetProperty("queryHistory");
        Assert.True(queryHistory.GetProperty("enabled").GetBoolean());
        Assert.Equal(30, queryHistory.GetProperty("retentionDays").GetInt32());
        Assert.False(queryHistory.GetProperty("hideAddresses").GetBoolean());
        Assert.Equal(365, before.GetProperty("statsRetentionDays").GetInt32());
        Assert.Equal("", before.GetProperty("loki").GetProperty("url").GetString());
        JsonElement serverLog = before.GetProperty("serverLog");
        string folder = serverLog.GetProperty("folder").GetString() ?? "";
        Assert.False(serverLog.GetProperty("logQueries").GetBoolean());
        int logDays = serverLog.GetProperty("retentionDays").GetInt32();

        object Body(
            bool enabled = true,
            int days = 7,
            bool hide = true,
            int? statDays = null,
            int serverLogDays = 14,
            bool logQueries = true,
            string url = " https://loki.example/loki/api/v1/push ",
            bool? localTime = false
        ) =>
            new
            {
                queryHistory = new { enabled, retentionDays = days, hideAddresses = hide },
                statsRetentionDays = statDays,
                serverLog = new { retentionDays = serverLogDays, folder, localTime, logQueries },
                loki = new { url },
            };

        JsonElement saved = (await SettingsCalls.PutAsync(web, "logging", Body())).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("https://loki.example/loki/api/v1/push", saved.GetProperty("loki").GetProperty("url").GetString());
        Assert.Equal(JsonValueKind.Null, saved.GetProperty("statsRetentionDays").ValueKind);
        Assert.NotEqual(14, logDays);

        // The server log's part is saved with the rest of the settings, and history's with its own options.
        JsonElement read = await SettingsCalls.GetAsync(web, "logging");
        Assert.Equal(7, read.GetProperty("queryHistory").GetProperty("retentionDays").GetInt32());
        Assert.Equal(14, read.GetProperty("serverLog").GetProperty("retentionDays").GetInt32());
        Assert.True(read.GetProperty("serverLog").GetProperty("logQueries").GetBoolean());
        Assert.Equal(new HistoryOptions(true, 7, 0, true, "https://loki.example/loki/api/v1/push"), history.Options);

        Record(history, DateTime.UtcNow, "192.0.2.1", "hidden.test", DnsServerResponseType.Recursive);
        JsonElement hidden = (await ListAsync(web, "queries"))[0];
        Assert.Equal(JsonValueKind.Null, hidden.GetProperty("clientAddress").ValueKind);
        Assert.Equal(JsonValueKind.Null, hidden.GetProperty("device").ValueKind);

        (await SettingsCalls.PutAsync(web, "logging", Body(enabled: false))).Expect(HttpStatusCode.OK);
        Record(history, DateTime.UtcNow, "192.0.2.1", "unlisted.test", DnsServerResponseType.Recursive);
        Assert.Equal(["hidden.test"], Names(await ListAsync(web, "queries")));

        V1Reply refused = await SettingsCalls.PutAsync(
            web,
            "logging",
            Body(days: 4000, statDays: 0, serverLogDays: -1, url: "ftp://loki.example/", localTime: null)
        );
        refused.Expect(HttpStatusCode.UnprocessableEntity, "validation-failed");
        JsonElement errors = refused.Json.GetProperty("errors");
        foreach (string field in (string[])
            [
                "queryHistory.retentionDays", "statsRetentionDays", "serverLog.retentionDays", "loki.url",
                "serverLog.localTime",
            ])
        {
            Assert.True(errors.TryGetProperty(field, out _), field + " in " + errors.GetRawText());
        }

        V1Reply missing = await SettingsCalls.PutAsync(web, "logging", new { statsRetentionDays = 30 });
        missing.Expect(HttpStatusCode.UnprocessableEntity, "validation-failed");
        Assert.True(missing.Json.GetProperty("errors").TryGetProperty("queryHistory.enabled", out _));

        // A refused change changed nothing.
        Assert.Equal(7, history.Options.QueryDays);
    }

    /// <summary>
    /// A cell is quoted when it holds a comma, a quote, or a line break, and a value a spreadsheet would run as a
    /// formula gets an apostrophe first: a device takes its name from whatever its DHCP client sends.
    /// </summary>
    [Theory]
    [InlineData("plain.test", "plain.test")]
    [InlineData("=1+1", "'=1+1")]
    [InlineData("+1", "'+1")]
    [InlineData("-1", "'-1")]
    [InlineData("@SUM(A1)", "'@SUM(A1)")]
    [InlineData("a,b", "\"a,b\"")]
    [InlineData("say \"hi\"", "\"say \"\"hi\"\"\"")]
    [InlineData("=a,b", "\"'=a,b\"")]
    [InlineData("", "")]
    [InlineData(null, "")]
    public void ACsvCell_IsQuotedWhenItMust_AndNeverAFormula(string? value, string cell)
    {
        Assert.Equal(cell, QueryEndpoints.CsvCell(new System.Text.StringBuilder(), value).ToString());
    }

    /// <summary>Records a query straight into the history, as the DNS server's answered-query thread would.</summary>
    private static void Record(
        QueryHistory history,
        DateTime at,
        string client,
        string name,
        DnsServerResponseType responseType,
        DnsResponseCode rcode = DnsResponseCode.NoError,
        BlockingVerdict? blocked = null
    ) =>
        history.Record(QueryHistoryTests.Query(at, client, name, responseType, rcode, blocked: blocked));

    private static QueryHistory History(WebServiceHarness web) => ((IApiHost)web.WebService).History;

    private static async Task AskAsync(WebServiceHarness web, string name)
    {
        DnsDatagram? response = await LoopbackServer.SendUdpAsync(
            web.DnsServer.LocalEndPoints[0],
            LoopbackServer.Question(name, IPAddress.Loopback),
            ReplyTimeout
        );
        Assert.NotNull(response);
    }

    /// <summary>The items of a list endpoint, read as the admin.</summary>
    private static async Task<JsonElement> ListAsync(WebServiceHarness web, string path) =>
        (await web.V1Async(HttpMethod.Get, path, session: await web.AdminSessionAsync()))
            .Expect(HttpStatusCode.OK).Json.GetProperty("items");

    private static string?[] Names(JsonElement items) =>
        [.. items.EnumerateArray().Select(static item => item.GetProperty("name").GetString())];

    private static async Task<string> TextAsync(WebServiceHarness web, string path, string session)
    {
        using HttpClient http = new() { BaseAddress = web.BaseAddress };
        using HttpRequestMessage request = new(HttpMethod.Get, "api/v1/" + path);
        request.Headers.Add("Cookie", WebServiceHarness.WebCookie + "=" + session);
        using HttpResponseMessage response = await http.SendAsync(request, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/csv", response.Content.Headers.ContentType?.MediaType);
        return await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
    }
}
