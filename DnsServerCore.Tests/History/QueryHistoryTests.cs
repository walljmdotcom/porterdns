using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using DnsServerCore.Api;
using DnsServerCore.ApplicationCommon;
using DnsServerCore.Blocking;
using DnsServerCore.Data;
using DnsServerCore.Dns;
using DnsServerCore.History;
using DnsServerCore.Tests.Auth;
using DnsServerCore.Tests.Devices;
using TechnitiumLibrary.Net.Dns;
using TechnitiumLibrary.Net.Dns.ResourceRecords;
using Xunit;

namespace DnsServerCore.Tests.History;

/// <summary>
/// The query history: what a recorded query's row holds, how rows are found again, the 15-minute counts and what is
/// read from them, hidden addresses, how long things are kept, and the copy of the older statistics.
/// </summary>
public sealed class QueryHistoryTests
{
    private const string DeviceA = "dev-a";
    private const string DeviceB = "dev-b";
    private const string ClientA = "192.0.2.10";
    private const string ClientB = "192.0.2.11";
    private const string Stranger = "198.51.100.7";

    private static readonly DateTime Noon = new(2026, 3, 1, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public async Task ARow_HoldsWhatWasAskedAndHowItEnded_AndPagesReadNewestFirst()
    {
        await using Rig rig = await Rig.OpenAsync();
        List<QueryRow> logged = [];
        rig.History.Logged += logged.Add;

        rig.Record(Query(Noon, ClientA, "WWW.Example.com", DnsServerResponseType.Authoritative, answer: "192.0.2.1"));
        rig.Record(
            Query(
                Noon.AddSeconds(1),
                Stranger,
                "ads.tracker.test",
                DnsServerResponseType.Blocked,
                DnsResponseCode.NxDomain,
                blocked: new BlockingVerdict(true, BlockingSource.Rule, 7, null, "tracker.test")
            )
        );
        rig.Record(
            Query(
                Noon.AddSeconds(2),
                ClientA,
                "cdn.example.com",
                DnsServerResponseType.Cached,
                type: DnsResourceRecordType.AAAA,
                protocol: DnsTransportProtocol.Tcp
            )
        );
        rig.Record(Query(Noon.AddSeconds(3), ClientB, "up.test", DnsServerResponseType.UpstreamBlocked));
        rig.Record(
            Query(
                Noon.AddSeconds(4),
                ClientB,
                "x.ads.test",
                DnsServerResponseType.Blocked,
                blocked: new BlockingVerdict(true, BlockingSource.List, null, 3, "||ads.test^")
            )
        );
        rig.Record(
            Query(
                Noon.AddSeconds(5),
                ClientB,
                "telemetry.vendor.test",
                DnsServerResponseType.Blocked,
                blocked: new BlockingVerdict(true, BlockingSource.Rule, 9, null, "(?i)^telemetry\\.", true)
            )
        );
        rig.Record(Query(Noon.AddSeconds(6), ClientB, "resolved.test", DnsServerResponseType.Recursive));

        QueryPage first = await rig.History.PageAsync(Everything, null, 4, TestContext.Current.CancellationToken);
        QueryPage second = await rig.History.PageAsync(
            Everything,
            first.NextBefore,
            4,
            TestContext.Current.CancellationToken
        );

        Assert.Equal(
            [
                "resolved.test Resolved dev=dev-b client=192.0.2.11 A NoError Udp by=//",
                "telemetry.vendor.test Blocked dev=dev-b client=192.0.2.11 A NoError Udp by=Pattern//9 "
                    + "(?i)^telemetry\\.",
                "x.ads.test Blocked dev=dev-b client=192.0.2.11 A NoError Udp by=List/3/ ||ads.test^",
                "up.test Blocked dev=dev-b client=192.0.2.11 A NoError Udp by=Upstream//",
            ],
            first.Items.Select(Describe)
        );
        Assert.Equal(
            [
                "cdn.example.com Cached dev=dev-a client=192.0.2.10 AAAA NoError Tcp by=//",
                "ads.tracker.test Blocked dev= client=198.51.100.7 A NxDomain Udp by=Rule//7 tracker.test",
                "www.example.com Local dev=dev-a client=192.0.2.10 A NoError Udp by=//",
            ],
            second.Items.Select(Describe)
        );
        Assert.Null(second.NextBefore);

        QueryRow local = second.Items[^1];
        Assert.Equal("""[{"type":"A","ttl":300,"data":"192.0.2.1"}]""", local.Answer);
        Assert.Equal(new DateTimeOffset(Noon), local.At);
        Assert.Null(first.Items[0].Answer);

        // A listener hears each row with the id it is stored under.
        Assert.Equal(
            second.Items.Concat(first.Items).Select(static row => row.Id).Order(),
            logged.Select(static row => row.Id)
        );
    }

    [Fact]
    public async Task Filters_FindQueriesByDeviceNameResultTypeCodeProtocolAndTime()
    {
        await using Rig rig = await Rig.OpenAsync();
        rig.Record(Query(Noon, ClientA, "example.com", DnsServerResponseType.Authoritative));
        rig.Record(Query(Noon.AddMinutes(1), ClientA, "ad.example.com", DnsServerResponseType.Blocked));
        rig.Record(Query(Noon.AddMinutes(2), ClientB, "deep.ad.example.com", DnsServerResponseType.Recursive));
        rig.Record(Query(Noon.AddMinutes(3), ClientB, "notexample.com", DnsServerResponseType.Recursive));
        rig.Record(
            Query(
                Noon.AddMinutes(4),
                ClientB,
                "other.test",
                DnsServerResponseType.Recursive,
                DnsResponseCode.ServerFailure,
                DnsResourceRecordType.AAAA,
                DnsTransportProtocol.Https
            )
        );

        Assert.Equal(["ad.example.com", "example.com"], await rig.NamesAsync(Everything with { DeviceId = DeviceA }));
        Assert.Equal(
            ["deep.ad.example.com", "ad.example.com", "example.com"],
            await rig.NamesAsync(Everything with { Domain = "Example.COM." })
        );
        Assert.Equal(
            ["deep.ad.example.com", "ad.example.com"],
            await rig.NamesAsync(Everything with { Domain = "ad.example.com" })
        );
        Assert.Equal(
            ["deep.ad.example.com"],
            await rig.NamesAsync(Everything with { Domain = "example.com", DeviceId = DeviceB })
        );
        Assert.Equal(["ad.example.com"], await rig.NamesAsync(Everything with { Result = QueryResult.Blocked }));
        Assert.Equal(["other.test"], await rig.NamesAsync(Everything with { Type = (int)DnsResourceRecordType.AAAA }));
        Assert.Equal(
            ["other.test"],
            await rig.NamesAsync(Everything with { Rcode = (int)DnsResponseCode.ServerFailure })
        );
        Assert.Equal(
            ["other.test"],
            await rig.NamesAsync(Everything with { Protocol = (int)DnsTransportProtocol.Https })
        );
        Assert.Equal(
            ["notexample.com", "deep.ad.example.com", "ad.example.com"],
            await rig.NamesAsync(Everything with { From = Noon.AddMinutes(1), To = Noon.AddMinutes(4) })
        );
        Assert.Empty(await rig.NamesAsync(Everything with { From = Noon.AddHours(1) }));
        Assert.Empty(await rig.NamesAsync(Everything with { To = Noon }));
        Assert.Empty(await rig.NamesAsync(Everything with { DeviceId = "nobody" }));

        // The counts leave the filter's own result out, so every result's count shows beside the one picked.
        Dictionary<QueryResult, long> counts = await rig.History.CountsAsync(
            Everything with { Domain = "example.com", Result = QueryResult.Blocked },
            TestContext.Current.CancellationToken
        );
        Assert.Equal(1, counts[QueryResult.Local]);
        Assert.Equal(1, counts[QueryResult.Blocked]);
        Assert.Equal(1, counts[QueryResult.Resolved]);
        Assert.False(counts.ContainsKey(QueryResult.Cached));
    }

    /// <summary>
    /// The result counts filtered by time and device come from the 15-minute buckets where whole ones fit and from
    /// rows at the ends. Each window must count what listing its rows does, whether its ends fall on a bucket or
    /// inside one, are left open, or lie inside a single bucket. Buckets from before the oldest stored row, as from
    /// a time history logged nothing, aren't counted.
    /// </summary>
    [Theory]
    [InlineData(null, null, null)]
    [InlineData(null, null, DeviceA)]
    [InlineData(null, null, DeviceB)]
    [InlineData(0, 60, null)]
    [InlineData(15, 45, null)]
    [InlineData(7, 52, null)]
    [InlineData(7, 52, DeviceA)]
    [InlineData(16, 29, null)]
    [InlineData(16, 29, DeviceB)]
    [InlineData(44, null, null)]
    [InlineData(null, 31, DeviceB)]
    [InlineData(-60, 200, null)]
    [InlineData(200, 260, null)]
    [InlineData(-300, -200, null)]
    public async Task Counts_ByTimeAndDevice_MatchTheListedRows(int? fromMinute, int? toMinute, string? deviceId)
    {
        await using Rig rig = await Rig.OpenAsync();
        CancellationToken ct = TestContext.Current.CancellationToken;

        // Buckets only, from before history logged queries.
        await rig.History.SetOptionsAsync(rig.History.Options with { LogQueries = false }, ct);
        for (int i = 0; i < 5; i++)
            rig.Record(Query(Noon.AddMinutes(-240 + i), ClientA, "unlogged.test", DnsServerResponseType.Cached));

        await rig.History.FlushAsync(ct);
        await rig.History.SetOptionsAsync(rig.History.Options with { LogQueries = true }, ct);

        DnsServerResponseType[] types =
        [
            DnsServerResponseType.Authoritative,
            DnsServerResponseType.Cached,
            DnsServerResponseType.Recursive,
            DnsServerResponseType.Blocked,
            DnsServerResponseType.Cached,
        ];
        string[] clients = [ClientA, ClientB, Stranger];
        for (int i = 0; i < 40; i++)
        {
            DateTime at = Noon.AddMinutes(i * 3).AddSeconds(i % 7);
            rig.Record(Query(at, clients[i % clients.Length], "n" + i + ".test", types[i % types.Length]));
        }

        QueryFilter filter = Everything with
        {
            From = fromMinute is int f ? new DateTimeOffset(Noon.AddMinutes(f)) : null,
            To = toMinute is int t ? new DateTimeOffset(Noon.AddMinutes(t)) : null,
            DeviceId = deviceId,
        };

        Dictionary<QueryResult, long> counts = await rig.History.CountsAsync(filter, ct);

        QueryPage page = await rig.History.PageAsync(filter, null, 1000, ct);
        Dictionary<QueryResult, long> listed = page.Items
            .GroupBy(static row => (QueryResult)row.Result)
            .ToDictionary(static group => group.Key, static group => (long)group.Count());

        Assert.Equal(listed.OrderBy(static p => p.Key), counts.OrderBy(static p => p.Key));
    }

    /// <summary>
    /// The top lists without a device read whole UTC days from the daily sums and rows at either end, and with one
    /// read its rows. Either way, each window's list must be what grouping its listed rows gives, whether it is
    /// day-aligned, inside a day, open at either end, or past the newest row, at a limit that cuts the list and one
    /// that doesn't. After retention deletes rows from inside a day, the lists must still match the rows left.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TopLists_MatchTheListedRows(bool afterRetention)
    {
        await using Rig rig = await Rig.OpenAsync();
        CancellationToken ct = TestContext.Current.CancellationToken;

        DateTime now = rig.Time.UtcNow;
        DateTime day0 = now.Date.AddDays(-3);
        string[] clients = [ClientA, ClientB, Stranger];
        int i = 0;
        for (DateTime at = day0.AddHours(5); at < now.AddMinutes(-10); at = at.AddMinutes(37), i++)
        {
            string name = i % 11 == 0 ? "rare.test" : "n" + (i * i % 7) + ".test";
            DnsServerResponseType type = i % 4 == 0 ? DnsServerResponseType.Blocked : DnsServerResponseType.Cached;
            rig.Record(Query(at, clients[i % clients.Length], name, type));
        }

        await rig.History.FlushAsync(ct);
        if (afterRetention)
        {
            await rig.History.SetOptionsAsync(rig.History.Options with { QueryDays = 2 }, ct);
            await rig.History.DeleteOldAsync(ct);

            // No daily sum outlives the rows it was made from.
            using DataStore data = await DataStore.OpenAsync(rig.Folder.Path, ct);
            long cutoff = new DateTimeOffset(now.AddDays(-2)).ToUnixTimeMilliseconds();
            object? older = await data.History.RunAsync(
                async (c, token) =>
                {
                    await using Microsoft.Data.Sqlite.SqliteCommand command = c.CreateCommand();
                    command.CommandText = "SELECT count(*) FROM domain_days WHERE day < $cutoff";
                    command.Parameters.AddWithValue("$cutoff", cutoff);
                    return await command.ExecuteScalarAsync(token);
                },
                ct
            );
            Assert.Equal(0L, (long)(older ?? -1L));
        }

        DateTime far = day0.AddDays(-1000);
        (DateTime From, DateTime To, string? DeviceId)[] windows =
        [
            (far, now.AddDays(1000), null),
            (day0, day0.AddDays(4), null),
            (day0.AddHours(5), day0.AddHours(77), null),
            (day0.AddHours(30), day0.AddHours(40), null),
            (day0.AddDays(1), day0.AddDays(2), null),
            (day0.AddHours(50), now.AddDays(1), null),
            (far, day0.AddHours(30), null),
            (far, day0.AddHours(-50), null),
            (far, now.AddDays(1000), DeviceA),
            (day0.AddHours(10), day0.AddHours(60), DeviceB),
        ];

        foreach ((DateTime from, DateTime to, string? deviceId) in windows)
        {
            QueryFilter filter = Everything with
            {
                From = new DateTimeOffset(from),
                To = new DateTimeOffset(to),
                DeviceId = deviceId,
            };
            List<QueryRow> listed = [.. (await rig.History.PageAsync(filter, null, 10_000, ct)).Items];

            foreach (int limit in (int[])[3, 1000])
            {
                List<DomainTotals> expected =
                [
                    .. listed.GroupBy(static row => row.Name)
                        .Select(static g => new DomainTotals(
                            g.Key,
                            g.Count(),
                            g.Count(static row => row.Result == (long)QueryResult.Blocked)
                        ))
                        .OrderByDescending(static t => t.Queries)
                        .ThenBy(static t => t.Name, StringComparer.Ordinal)
                        .Take(limit),
                ];
                List<DomainTotals> top = await rig.History.TopDomainsAsync(filter.From.Value, filter.To.Value,
                    deviceId, limit, ct);
                Assert.Equal(expected, top);

                List<(string, long)> expectedBlocked =
                [
                    .. listed.Where(static row => row.Result == (long)QueryResult.Blocked)
                        .GroupBy(static row => row.Name)
                        .Select(static g => (g.Key, (long)g.Count()))
                        .OrderByDescending(static t => t.Item2)
                        .ThenBy(static t => t.Key, StringComparer.Ordinal)
                        .Take(limit),
                ];
                List<BlockedDomainTotals> topBlocked = await rig.History.TopBlockedDomainsAsync(filter.From.Value,
                    filter.To.Value, deviceId, limit, ct);
                Assert.Equal(expectedBlocked, topBlocked.Select(static t => (t.Name, t.Queries)));
            }
        }
    }

    [Fact]
    public async Task Counts_AreKeptPer15MinutesAndDevice_AndReadInWiderBuckets()
    {
        await using Rig rig = await Rig.OpenAsync();
        const DnsServerResponseType blocked = DnsServerResponseType.Blocked;
        const DnsServerResponseType resolved = DnsServerResponseType.Recursive;
        rig.Record(Query(Noon.AddMinutes(1), ClientA, "a.test", DnsServerResponseType.Authoritative));
        rig.Record(Query(Noon.AddMinutes(14), ClientA, "b.test", blocked, DnsResponseCode.NxDomain));
        rig.Record(Query(Noon.AddMinutes(16), ClientB, "c.test", DnsServerResponseType.Cached));
        rig.Record(Query(Noon.AddMinutes(70), ClientB, "d.test", resolved, DnsResponseCode.Refused));
        rig.Record(Query(Noon.AddMinutes(71), Stranger, "e.test", resolved, DnsResponseCode.ServerFailure));
        rig.Record(Dropped(Noon.AddMinutes(72), Stranger));
        rig.Record(Query(Noon.AddHours(3), ClientA, "late.test", DnsServerResponseType.Recursive));

        StatSeries quarters = await rig.History.StatsAsync(
            Noon,
            Noon.AddHours(2),
            TimeSpan.FromMinutes(15),
            null,
            TestContext.Current.CancellationToken
        );

        Assert.Equal(8, quarters.Buckets.Count);
        Assert.Equal(new DateTimeOffset(Noon.AddMinutes(15)), quarters.Buckets[1].Start);
        Assert.Equal([2, 1, 0, 0, 3, 0, 0, 0], quarters.Buckets.Select(static bucket => bucket.Counts.Queries));
        Assert.Equal(new StatCounts(1, 1, 2, 1, 1, 2, 1, 1, 1), quarters.Totals);
        Assert.Equal(6, quarters.Totals.Queries);
        Assert.Equal(2, quarters.Devices);

        StatSeries hours = await rig.History.StatsAsync(
            Noon,
            Noon.AddHours(2),
            TimeSpan.FromHours(1),
            null,
            TestContext.Current.CancellationToken
        );
        Assert.Equal([3, 3], hours.Buckets.Select(static bucket => bucket.Counts.Queries));
        Assert.Equal(1, hours.Buckets[1].Counts.Dropped);

        StatSeries oneDevice = await rig.History.StatsAsync(
            Noon,
            Noon.AddHours(2),
            TimeSpan.FromHours(1),
            DeviceB,
            TestContext.Current.CancellationToken
        );
        Assert.Equal([1, 1], oneDevice.Buckets.Select(static bucket => bucket.Counts.Queries));
        Assert.Equal(1, oneDevice.Devices);

        // A query dropped before its question was read, as the rate limit drops one, is counted and not listed.
        Assert.DoesNotContain("", await rig.NamesAsync(Everything));
        Assert.Equal(6, (await rig.NamesAsync(Everything)).Count);

        List<DeviceTotals> devices = await rig.History.TopDevicesAsync(
            Noon,
            Noon.AddHours(4),
            10,
            TestContext.Current.CancellationToken
        );
        Assert.Equal(
            [new DeviceTotals(DeviceA, 3, 1), new DeviceTotals(DeviceB, 2, 0)],
            devices
        );
        Dictionary<string, DeviceTotals> since = await rig.History.DeviceTotalsAsync(
            Noon.AddHours(1),
            TestContext.Current.CancellationToken
        );
        Assert.Equal(new DeviceTotals(DeviceA, 1, 0), since[DeviceA]);
    }

    /// <summary>
    /// Day buckets are the server's days: a query a minute either side of its midnight lands in the day it was asked
    /// in, and the 23-hour day the clocks go forward holds everything from its midnight to the next.
    /// </summary>
    [Fact]
    public async Task DayBuckets_SplitAtTheServersMidnight_AcrossADaylightSavingChange()
    {
        await using Rig rig = await Rig.OpenAsync();
        TimeZoneInfo zone = TestZones.Eastern;
        DateTime springForward = new(2026, 3, 8, 5, 0, 0, DateTimeKind.Utc);
        DateTime nextMidnight = new(2026, 3, 9, 4, 0, 0, DateTimeKind.Utc);
        const DnsServerResponseType resolved = DnsServerResponseType.Recursive;

        rig.Record(Query(springForward.AddMinutes(-1), ClientA, "before.test", resolved));
        rig.Record(Query(springForward.AddMinutes(1), ClientA, "after.test", resolved));
        rig.Record(Query(nextMidnight.AddMinutes(-1), ClientA, "late.test", resolved));
        rig.Record(Query(nextMidnight.AddMinutes(1), ClientA, "next.test", resolved));

        (DateTimeOffset from, DateTimeOffset to) =
            ServerDay.LastDays(3, new DateTimeOffset(nextMidnight.AddHours(12)), zone);
        StatSeries days = await rig.History.StatsAsync(
            from,
            to,
            ServerDay.Starts(from, to, zone),
            null,
            TestContext.Current.CancellationToken
        );

        Assert.Equal(
            [new DateTimeOffset(springForward.AddDays(-1)), new DateTimeOffset(springForward), new(nextMidnight)],
            days.Buckets.Select(static bucket => bucket.Start)
        );
        Assert.Equal([1, 2, 1], days.Buckets.Select(static bucket => bucket.Counts.Queries));
    }

    /// <summary>
    /// Each row's answer is the JSON a new writer makes of its first 8 records, whatever answer was written before
    /// it: a short answer after a long one keeps nothing of the long one, and escaping is the same every time.
    /// </summary>
    [Fact]
    public async Task EachAnswer_IsWrittenWhole_WhateverWasWrittenBeforeIt()
    {
        await using Rig rig = await Rig.OpenAsync();
        DnsResourceRecord[][] answers =
        [
            [.. Enumerable.Range(1, 9).Select(static i => A("many.test", "192.0.2." + i))],
            [A("one.test", "192.0.2.1")],
            [
                new("alias.test", DnsResourceRecordType.CNAME, DnsClass.IN, 60, new DnsCNAMERecordData("target.test")),
                A("target.test", "192.0.2.7"),
            ],
            [new("text.test", DnsResourceRecordType.TXT, DnsClass.IN, 60, new DnsTXTRecordData("\"hi\" <b> café"))],
            [],
            [A("again.test", "192.0.2.2")],
        ];

        for (int i = 0; i < answers.Length; i++)
        {
            AnsweredQuery query = Query(Noon.AddSeconds(i), ClientA, "q.test", DnsServerResponseType.Recursive);
            DnsDatagram response = new(1, true, DnsOpcode.StandardQuery, false, false, true, true, false, false,
                DnsResponseCode.NoError, query.Response?.Question, answers[i]);
            rig.Record(query with { Response = response });
        }

        IReadOnlyList<QueryRow> rows = await rig.RowsAsync();
        Assert.Equal(
            answers.Select(FreshAnswerJson),
            rows.OrderBy(static row => row.Id).Select(static row => row.Answer)
        );
        Assert.Equal("""[{"type":"A","ttl":300,"data":"192.0.2.1"}]""", rows[^2].Answer);
        using JsonDocument many = JsonDocument.Parse(rows[^1].Answer ?? "");
        Assert.Equal(8, many.RootElement.GetArrayLength());

        static DnsResourceRecord A(string name, string address) =>
            new(name, DnsResourceRecordType.A, DnsClass.IN, 300, new DnsARecordData(IPAddress.Parse(address)));

        static string? FreshAnswerJson(DnsResourceRecord[] records)
        {
            if (records.Length == 0)
                return null;

            ArrayBufferWriter<byte> buffer = new();
            using (Utf8JsonWriter writer = new(buffer))
            {
                writer.WriteStartArray();
                foreach (DnsResourceRecord record in records.Take(8))
                {
                    writer.WriteStartObject();
                    writer.WriteString("type", ApiDns.TypeName(record.Type));
                    writer.WriteNumber("ttl", record.TTL);
                    writer.WriteString("data", ApiDns.DataText(record.RDATA));
                    writer.WriteEndObject();
                }

                writer.WriteEndArray();
            }

            return Encoding.UTF8.GetString(buffer.WrittenSpan);
        }
    }

    /// <summary>
    /// The totals since start count as upstream's metrics did: a query its upstream blocked is resolved, or cached,
    /// and blocked too, a dropped query has no response code and no client, a mapped IPv4 address is the same client
    /// as the IPv4 address, and deleting the statistics leaves the totals alone.
    /// </summary>
    [Fact]
    public async Task Totals_CountAsUpstreamsMetricsDid()
    {
        await using Rig rig = await Rig.OpenAsync();
        const DnsResponseCode NoError = DnsResponseCode.NoError;

        rig.Record(Query(Noon, ClientA, "local.test", DnsServerResponseType.Authoritative));
        rig.Record(Query(Noon, ClientA, "resolved.test", DnsServerResponseType.Recursive));
        rig.Record(Query(Noon, ClientB, "cached.test", DnsServerResponseType.Cached, DnsResponseCode.NxDomain));
        rig.Record(Query(Noon, Stranger, "ads.test", DnsServerResponseType.Blocked, NoError));
        rig.Record(Query(Noon, ClientB, "up.test", DnsServerResponseType.UpstreamBlocked, NoError));
        rig.Record(
            Query(
                Noon,
                "::ffff:" + ClientA,
                "upcached.test",
                DnsServerResponseType.UpstreamBlockedCached,
                DnsResponseCode.ServerFailure
            )
        );
        rig.Record(Query(Noon, ClientB, "refused.test", DnsServerResponseType.Recursive, DnsResponseCode.Refused));
        rig.Record(Dropped(Noon, "198.51.100.99", "busy.test"));
        rig.Record(Dropped(Noon, "198.51.100.98"));

        QueryTotals expected = new(
            Queries: 9,
            NoError: 4,
            ServerFailure: 1,
            NxDomain: 1,
            Refused: 1,
            Authoritative: 1,
            Recursive: 3,
            Cached: 2,
            Blocked: 3,
            Dropped: 2,
            Clients: 3
        );
        Assert.Equal(expected, rig.History.Totals);

        await rig.History.DeleteStatsAsync(TestContext.Current.CancellationToken);
        Assert.Equal(expected, rig.History.Totals);
    }

    /// <summary>
    /// A query the server read and sent no answer to is listed as dropped, with no response code, answer, or
    /// forwarder, and the answered queries beside it are listed as before. Every way of reading the list picks it out
    /// or leaves it out by result, the response code filter never matches it, and it is counted and heard.
    /// </summary>
    [Fact]
    public async Task ADroppedQuery_IsListedAsDropped_FilteredByResult_CountedAndHeard()
    {
        await using Rig rig = await Rig.OpenAsync();
        List<QueryRow> logged = [];
        rig.History.Logged += logged.Add;

        rig.Record(Query(Noon, ClientA, "answered.test", DnsServerResponseType.Recursive, answer: "192.0.2.1"));
        rig.Record(
            Dropped(Noon.AddSeconds(1), ClientA, "Busy.Test", DnsResourceRecordType.AAAA, DnsTransportProtocol.Tcp)
        );
        rig.Record(Query(Noon.AddSeconds(2), ClientB, "x.ads.test", DnsServerResponseType.Blocked));
        rig.Record(Dropped(Noon.AddSeconds(3), Stranger));
        rig.Record(Dropped(Noon.AddSeconds(4), ClientB, "other.test"));

        QueryPage page = await rig.History.PageAsync(Everything, null, 10, TestContext.Current.CancellationToken);
        Assert.Equal(
            [
                "other.test Dropped dev=dev-b client=192.0.2.11 A  Udp by=//",
                "x.ads.test Blocked dev=dev-b client=192.0.2.11 A NoError Udp by=//",
                "busy.test Dropped dev=dev-a client=192.0.2.10 AAAA  Tcp by=//",
                "answered.test Resolved dev=dev-a client=192.0.2.10 A NoError Udp by=//",
            ],
            page.Items.Select(Describe)
        );

        QueryRow busy = page.Items[2];
        Assert.Null(busy.Rcode);
        Assert.Null(busy.Answer);
        Assert.Null(busy.Via);
        Assert.Equal(7000, busy.DurationUs);
        Assert.Equal("""[{"type":"A","ttl":300,"data":"192.0.2.1"}]""", page.Items[3].Answer);

        QueryFilter dropped = Everything with { Result = QueryResult.Dropped };
        Assert.Equal(["other.test", "busy.test"], await rig.NamesAsync(dropped));
        Assert.Equal(["other.test"], await rig.NamesAsync(dropped with { DeviceId = DeviceB }));
        Assert.Equal(["busy.test"], await rig.NamesAsync(dropped with { Domain = "busy.test" }));
        Assert.Empty(await rig.NamesAsync(dropped with { Domain = "ads.test" }));
        Assert.Equal(["answered.test"], await rig.NamesAsync(Everything with { Result = QueryResult.Resolved }));
        Assert.Equal(["x.ads.test"], await rig.NamesAsync(Everything with { Result = QueryResult.Blocked }));
        Assert.Equal(
            ["x.ads.test", "answered.test"],
            await rig.NamesAsync(Everything with { Rcode = (int)DnsResponseCode.NoError })
        );
        Assert.Equal(["busy.test"], await rig.NamesAsync(Everything with { Type = (int)DnsResourceRecordType.AAAA }));
        Assert.Equal(
            ["busy.test"],
            await rig.NamesAsync(Everything with { Protocol = (int)DnsTransportProtocol.Tcp })
        );

        // The counts leave the filter's own result out, and take the other filters.
        Dictionary<QueryResult, long> counts = await rig.History.CountsAsync(
            Everything with { Result = QueryResult.Blocked },
            TestContext.Current.CancellationToken
        );
        Assert.Equal(2, counts[QueryResult.Dropped]);
        Assert.Equal(1, counts[QueryResult.Resolved]);
        Assert.Equal(1, counts[QueryResult.Blocked]);
        Dictionary<QueryResult, long> answered = await rig.History.CountsAsync(
            Everything with { Rcode = (int)DnsResponseCode.NoError },
            TestContext.Current.CancellationToken
        );
        Assert.False(answered.ContainsKey(QueryResult.Dropped));

        // The buckets count every drop, listed or not, and no response code for any of them.
        StatSeries series = await rig.History.StatsAsync(
            Noon,
            Noon.AddHours(1),
            TimeSpan.FromHours(1),
            null,
            TestContext.Current.CancellationToken
        );
        Assert.Equal(new StatCounts(0, 0, 1, 1, 3, 2, 0, 0, 0), series.Totals);

        Assert.Equal(
            [QueryResult.Resolved, QueryResult.Dropped, QueryResult.Blocked, QueryResult.Dropped],
            logged.Select(static row => (QueryResult)row.Result)
        );
    }

    [Fact]
    public async Task TopNames_AndANamesTotals_ComeFromTheRows()
    {
        await using Rig rig = await Rig.OpenAsync();
        BlockingVerdict byList = new(true, BlockingSource.List, null, 3, "||ads.test^");
        BlockingVerdict byRule = new(true, BlockingSource.Rule, 5, null, "ads.test");

        for (int i = 0; i < 3; i++)
            rig.Record(Query(Noon.AddSeconds(i), ClientA, "busy.test", DnsServerResponseType.Recursive));

        rig.Record(Query(Noon.AddSeconds(10), ClientA, "x.ads.test", DnsServerResponseType.Blocked, blocked: byList));
        rig.Record(Query(Noon.AddSeconds(11), ClientB, "x.ads.test", DnsServerResponseType.Blocked, blocked: byRule));
        rig.Record(Query(Noon.AddSeconds(12), Stranger, "y.ads.test", DnsServerResponseType.Blocked, blocked: byList));
        rig.Record(Query(Noon.AddSeconds(13), ClientB, "ads.test", DnsServerResponseType.Recursive));
        rig.Record(Query(Noon.AddHours(2), ClientB, "later.test", DnsServerResponseType.Recursive));

        DateTimeOffset to = Noon.AddHours(1);
        Assert.Equal(
            [new DomainTotals("busy.test", 3, 0), new DomainTotals("x.ads.test", 2, 2)],
            await rig.History.TopDomainsAsync(Noon, to, null, 2, TestContext.Current.CancellationToken)
        );
        Assert.Equal(
            [new DomainTotals("ads.test", 1, 0), new DomainTotals("x.ads.test", 1, 1)],
            await rig.History.TopDomainsAsync(Noon, to, DeviceB, 10, TestContext.Current.CancellationToken)
        );

        // What blocked a name most recently stands for the name.
        Assert.Equal(
            [
                new BlockedDomainTotals("x.ads.test", 2, BlockedBy.Rule, null, 5, "ads.test"),
                new BlockedDomainTotals("y.ads.test", 1, BlockedBy.List, 3, null, "||ads.test^"),
            ],
            await rig.History.TopBlockedDomainsAsync(Noon, to, null, 10, TestContext.Current.CancellationToken)
        );

        Assert.Equal(
            (4L, 3L, 3L),
            await rig.History.DomainAsync("ads.test", Noon, to, TestContext.Current.CancellationToken)
        );
        Assert.Equal(
            (0L, 0L, 0L),
            await rig.History.DomainAsync("nothing.test", Noon, to, TestContext.Current.CancellationToken)
        );
    }

    [Fact]
    public async Task HiddenAddresses_StoreAHashInPlaceOfTheClientAndDevice()
    {
        await using Rig rig = await Rig.OpenAsync();
        HistoryOptions hidden = rig.History.Options with { HideAddresses = true };
        await rig.History.SetOptionsAsync(hidden, TestContext.Current.CancellationToken);

        rig.Record(Query(Noon, ClientA, "one.test", DnsServerResponseType.Recursive));
        rig.Record(Query(Noon.AddSeconds(1), ClientA, "one.test", DnsServerResponseType.Recursive));
        rig.Record(Query(Noon.AddSeconds(2), ClientB, "one.test", DnsServerResponseType.Recursive));

        QueryPage page = await rig.History.PageAsync(Everything, null, 10, TestContext.Current.CancellationToken);
        Assert.All(
            page.Items,
            static row =>
            {
                Assert.Null(row.Client);
                Assert.Null(row.DeviceId);
            }
        );

        // The hash still tells one client from another, and is the same for one client's every row.
        (long queries, long clients, long _) = await rig.History.DomainAsync(
            "one.test",
            Noon,
            Noon.AddHours(1),
            TestContext.Current.CancellationToken
        );
        Assert.Equal((3L, 2L), (queries, clients));
        List<object?[]> hashes = await AuthStore.RowsAsync(
            rig.Folder.Path,
            "SELECT DISTINCT length(client_hash) FROM queries",
            DatabaseName.History
        );
        Assert.Equal(8L, Assert.Single(hashes)[0]);

        StatSeries series = await rig.History.StatsAsync(
            Noon,
            Noon.AddHours(1),
            TimeSpan.FromHours(1),
            null,
            TestContext.Current.CancellationToken
        );
        Assert.Equal(3, series.Totals.Queries);
        Assert.Equal(0, series.Devices);

        // The setting is stored, and a new history reads it.
        await using Rig reopened = await Rig.OpenAsync(rig.Folder);
        Assert.True(reopened.History.Options.HideAddresses);
    }

    [Fact]
    public async Task WithLoggingOff_QueriesAreCountedAndNotListed()
    {
        await using Rig rig = await Rig.OpenAsync();
        await rig.History.SetOptionsAsync(
            rig.History.Options with { LogQueries = false },
            TestContext.Current.CancellationToken
        );

        rig.Record(Query(Noon, ClientA, "quiet.test", DnsServerResponseType.Recursive));
        rig.Record(Dropped(Noon, ClientA, "quiet.test"));

        Assert.Empty(await rig.NamesAsync(Everything));
        StatSeries series = await rig.History.StatsAsync(
            Noon,
            Noon.AddHours(1),
            TimeSpan.FromHours(1),
            null,
            TestContext.Current.CancellationToken
        );
        Assert.Equal(2, series.Totals.Queries);
        Assert.Equal(1, series.Totals.Dropped);
    }

    [Fact]
    public async Task OldRowsAndBuckets_AreDeletedAfterTheirDays_AndEverythingOnRequest()
    {
        await using Rig rig = await Rig.OpenAsync();
        await rig.History.SetOptionsAsync(
            rig.History.Options with { QueryDays = 2, StatDays = 5 },
            TestContext.Current.CancellationToken
        );
        DateTime now = rig.Time.UtcNow;

        rig.Record(Query(now.AddDays(-6), ClientA, "ancient.test", DnsServerResponseType.Recursive));
        rig.Record(Query(now.AddDays(-3), ClientA, "old.test", DnsServerResponseType.Recursive));
        rig.Record(Query(now.AddHours(-1), ClientA, "new.test", DnsServerResponseType.Recursive));
        await rig.History.FlushAsync(TestContext.Current.CancellationToken);

        await rig.History.DeleteOldAsync(TestContext.Current.CancellationToken);

        Assert.Equal(["new.test"], await rig.NamesAsync(Everything));
        Assert.Equal(2, await rig.TotalAsync(now.AddDays(-30), now));

        // Zero days keeps everything.
        await rig.History.SetOptionsAsync(
            rig.History.Options with { QueryDays = 0, StatDays = 0 },
            TestContext.Current.CancellationToken
        );
        rig.Time.Advance(TimeSpan.FromDays(400));
        await rig.History.DeleteOldAsync(TestContext.Current.CancellationToken);
        Assert.Equal(["new.test"], await rig.NamesAsync(Everything));

        await rig.History.DeleteQueriesAsync(TestContext.Current.CancellationToken);
        Assert.Empty(await rig.NamesAsync(Everything));
        Assert.Equal(2, await rig.TotalAsync(now.AddDays(-30), now));

        await rig.History.DeleteStatsAsync(TestContext.Current.CancellationToken);
        Assert.Equal(0, await rig.TotalAsync(now.AddDays(-30), now));

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => rig.History.SetOptionsAsync(
                rig.History.Options with { QueryDays = -1 },
                TestContext.Current.CancellationToken
            )
        );
    }

    /// <summary>A reopened history gives out ids that carry on from the stored ones.</summary>
    [Fact]
    public async Task Ids_CarryOnFromTheStoredOnes_AfterAReopen()
    {
        using ConfigFolder folder = new();
        await using (Rig first = await Rig.OpenAsync(folder))
        {
            first.Record(Query(Noon, ClientA, "first.test", DnsServerResponseType.Recursive));
            await first.History.FlushAsync(TestContext.Current.CancellationToken);
        }

        await using Rig second = await Rig.OpenAsync(folder);

        second.Record(Query(Noon.AddSeconds(1), ClientA, "second.test", DnsServerResponseType.Recursive));
        QueryPage page = await second.History.PageAsync(Everything, null, 10, TestContext.Current.CancellationToken);
        Assert.Equal(["second.test", "first.test"], page.Items.Select(static row => row.Name));
        Assert.Equal(page.Items[1].Id + 1, page.Items[0].Id);
    }

    [Theory]
    [InlineData("example.com", "com.example.")]
    [InlineData("a.b.example.com", "com.example.b.a.")]
    [InlineData("localhost", "localhost.")]
    [InlineData("", "")]
    public void ANamesLabels_AreReversed(string name, string reversed)
    {
        Assert.Equal(reversed, QueryHistory.ReverseName(name));
    }

    public static TheoryData<string, DnsServerResponseType, string?, string?> Sources() =>
        new()
        {
            { "resolved through a forwarder", DnsServerResponseType.Recursive, "192.0.2.53", "192.0.2.53" },
            {
                "resolved through a DoH forwarder",
                DnsServerResponseType.Recursive,
                "https://dns.example/dns-query",
                "https://dns.example/dns-query"
            },
            { "resolved from the root servers", DnsServerResponseType.Recursive, "root", AnswerSource.RootServersVia },
            { "resolved with no source", DnsServerResponseType.Recursive, null, null },
            { "cached from a forwarder", DnsServerResponseType.Cached, "192.0.2.53:5353", "192.0.2.53:5353" },
            { "cached from the root servers", DnsServerResponseType.Cached, "root", AnswerSource.RootServersVia },
            { "local", DnsServerResponseType.Authoritative, "192.0.2.53", null },
            { "blocked", DnsServerResponseType.Blocked, "192.0.2.53", null },
            { "blocked upstream", DnsServerResponseType.UpstreamBlocked, "192.0.2.53", null },
            { "blocked upstream, cached", DnsServerResponseType.UpstreamBlockedCached, "192.0.2.53", null },
        };

    /// <summary>
    /// A resolved or cached query's row names where its answer came from, and every other row names nothing, even
    /// when its response carries a name server.
    /// </summary>
    [Theory]
    [MemberData(nameof(Sources))]
    public async Task Via_NamesTheSourceOfAResolvedOrCachedAnswer_AndNothingElse(
        string what,
        DnsServerResponseType type,
        string? source,
        string? via
    )
    {
        await using Rig rig = await Rig.OpenAsync();
        NameServerAddress? server = source switch
        {
            null => null,
            "root" => AnswerSource.RootServers,
            _ when source.StartsWith("https:", StringComparison.Ordinal) =>
                NameServerAddress.Parse(source, DnsTransportProtocol.Https),
            _ => NameServerAddress.Parse(source, DnsTransportProtocol.Udp),
        };

        rig.Record(Query(Noon, ClientA, "via.test", type, source: server));

        QueryRow row = Assert.Single(await rig.RowsAsync());
        Assert.True(via == row.Via, what + " recorded " + (row.Via ?? "null"));
    }

    [Fact]
    public async Task Via_IsNullForADroppedQuery()
    {
        await using Rig rig = await Rig.OpenAsync();

        rig.Record(Dropped(Noon, ClientA, "dropped.test"));

        QueryRow row = Assert.Single(await rig.RowsAsync());
        Assert.Equal(QueryResult.Dropped, (QueryResult)row.Result);
        Assert.Null(row.Via);
    }

    /// <summary>
    /// Grouping by name reads the same rows the list does under every kind of filter and pairs of them: each name's
    /// count, devices, first and last time, and counts by result must be what grouping the listed rows gives, its
    /// counts by result must add up to its count, and what blocked it must be what blocked its newest blocked row.
    /// </summary>
    [Theory]
    [InlineData("everything")]
    [InlineData("device")]
    [InlineData("domain")]
    [InlineData("result")]
    [InlineData("type")]
    [InlineData("rcode")]
    [InlineData("protocol")]
    [InlineData("time")]
    [InlineData("domain and device")]
    [InlineData("domain and result")]
    [InlineData("domain and time")]
    [InlineData("device and result")]
    [InlineData("device and type")]
    public async Task Domains_GroupTheRowsEachFilterLists(string filterName)
    {
        await using Rig rig = await Rig.OpenAsync();
        CancellationToken ct = TestContext.Current.CancellationToken;
        RecordMixedQueries(rig);

        QueryFilter filter = filterName switch
        {
            "everything" => Everything,
            "device" => Everything with { DeviceId = DeviceA },
            "domain" => Everything with { Domain = "example.com" },
            "result" => Everything with { Result = QueryResult.Blocked },
            "type" => Everything with { Type = (int)DnsResourceRecordType.AAAA },
            "rcode" => Everything with { Rcode = (int)DnsResponseCode.ServerFailure },
            "protocol" => Everything with { Protocol = (int)DnsTransportProtocol.Tcp },
            "time" => Everything with { From = Noon.AddMinutes(2), To = Noon.AddMinutes(19) },
            "domain and device" => Everything with { Domain = "example.com", DeviceId = DeviceB },
            "domain and result" => Everything with { Domain = "ad.example.com", Result = QueryResult.Blocked },
            "domain and time" => Everything with { Domain = "example.com", From = Noon.AddMinutes(4) },
            "device and result" => Everything with { DeviceId = DeviceA, Result = QueryResult.Cached },
            "device and type" => Everything with { DeviceId = DeviceB, Type = (int)DnsResourceRecordType.AAAA },
            _ => throw new ArgumentOutOfRangeException(nameof(filterName)),
        };

        List<string> expected = Grouped((await rig.History.PageAsync(filter, null, 1000, ct)).Items);
        QueryDomainPage page = await rig.History.DomainsAsync(filter, null, 1000, ct);

        Assert.NotEmpty(expected);
        Assert.Equal(expected, page.Items.Select(DescribeDomain));
        Assert.Null(page.Next);
        Assert.All(
            page.Items,
            static row => Assert.Equal(
                row.Queries,
                row.Local + row.Resolved + row.Cached + row.Blocked + row.Dropped
            )
        );
    }

    /// <summary>
    /// Pages of names, read by cursor at any page size, give every name once in order of count and then name, across
    /// runs of names with the same count. Queries recorded after the first page don't change the later ones, so no
    /// name moves between pages, shows twice, or is skipped.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(6)]
    [InlineData(7)]
    [InlineData(100)]
    public async Task Domains_PageByCursorAcrossTies(int limit)
    {
        await using Rig rig = await Rig.OpenAsync();
        CancellationToken ct = TestContext.Current.CancellationToken;
        string[] asked = ["g.test", "c.test", "a.test", "e.test", "b.test", "a.test", "d.test", "c.test", "f.test",
            "b.test", "a.test", "d.test"];
        for (int i = 0; i < asked.Length; i++)
            rig.Record(Query(Noon.AddSeconds(i), ClientA, asked[i], DnsServerResponseType.Recursive));

        List<string> names = [];
        QueryDomainCursor? after = null;
        int pages = 0;
        do
        {
            QueryDomainPage page = await rig.History.DomainsAsync(Everything, after, limit, ct);
            Assert.InRange(page.Items.Count, 1, limit);
            names.AddRange(page.Items.Select(static row => row.Name + "=" + row.Queries));
            after = page.Next;
            pages++;

            if (pages == 1)
            {
                for (int i = 0; i < 3; i++)
                    rig.Record(Query(Noon.AddMinutes(1), ClientB, "g.test", DnsServerResponseType.Recursive));

                rig.Record(Query(Noon.AddMinutes(1), ClientB, "h.test", DnsServerResponseType.Recursive));
            }
        }
        while (after is not null);

        Assert.Equal(
            ["a.test=3", "b.test=2", "c.test=2", "d.test=2", "e.test=1", "f.test=1", "g.test=1"],
            names
        );
        Assert.Equal((7 + limit - 1) / limit, pages);
    }

    /// <summary>A filter, or a history, that holds no queries gives an empty page with no cursor.</summary>
    [Theory]
    [InlineData("no queries at all")]
    [InlineData("from after the newest")]
    [InlineData("to before the oldest")]
    [InlineData("a range between two queries")]
    [InlineData("a domain nobody asked for")]
    [InlineData("a device that asked nothing")]
    [InlineData("a result no query had")]
    [InlineData("a domain and a device that never met")]
    public async Task Domains_AreEmpty_WhenNothingMatches(string caseName)
    {
        await using Rig rig = await Rig.OpenAsync();
        CancellationToken ct = TestContext.Current.CancellationToken;
        if (caseName != "no queries at all")
        {
            rig.Record(Query(Noon, ClientA, "one.test", DnsServerResponseType.Recursive));
            rig.Record(Query(Noon.AddMinutes(10), ClientB, "two.test", DnsServerResponseType.Cached));
        }

        QueryFilter filter = caseName switch
        {
            "no queries at all" => Everything,
            "from after the newest" => Everything with { From = Noon.AddHours(1) },
            "to before the oldest" => Everything with { To = Noon },
            "a range between two queries" => Everything with { From = Noon.AddMinutes(1), To = Noon.AddMinutes(9) },
            "a domain nobody asked for" => Everything with { Domain = "three.test" },
            "a device that asked nothing" => Everything with { DeviceId = "nobody" },
            "a result no query had" => Everything with { Result = QueryResult.Dropped },
            "a domain and a device that never met" => Everything with { Domain = "one.test", DeviceId = DeviceB },
            _ => throw new ArgumentOutOfRangeException(nameof(caseName)),
        };

        QueryDomainPage page = await rig.History.DomainsAsync(filter, null, 100, ct);

        Assert.Empty(page.Items);
        Assert.Null(page.Next);
    }

    /// <summary>
    /// A name's block is its newest blocked query's among those the filter matches, whatever came after it, and none
    /// when none of them was blocked. Devices count each known device once and each other client once, by its hash
    /// while addresses are hidden.
    /// </summary>
    [Fact]
    public async Task Domains_SayTheNewestBlock_AndCountDevices()
    {
        await using Rig rig = await Rig.OpenAsync();
        CancellationToken ct = TestContext.Current.CancellationToken;
        BlockingVerdict byList = new(true, BlockingSource.List, null, 3, "||ads.test^");
        BlockingVerdict byRule = new(true, BlockingSource.Rule, 5, null, "ads.test");

        rig.Record(Query(Noon, ClientA, "x.ads.test", DnsServerResponseType.Blocked, blocked: byList));
        rig.Record(Query(Noon.AddMinutes(1), ClientB, "x.ads.test", DnsServerResponseType.Blocked, blocked: byRule));
        rig.Record(Query(Noon.AddMinutes(2), Stranger, "x.ads.test", DnsServerResponseType.Recursive));
        rig.Record(Query(Noon.AddMinutes(3), Stranger, "x.ads.test", DnsServerResponseType.Recursive));
        rig.Record(Query(Noon.AddMinutes(4), ClientA, "up.test", DnsServerResponseType.Blocked, blocked: byRule));
        rig.Record(Query(Noon.AddMinutes(5), ClientA, "up.test", DnsServerResponseType.UpstreamBlocked));
        rig.Record(Query(Noon.AddMinutes(6), ClientA, "fine.test", DnsServerResponseType.Cached));

        Assert.Equal(
            [
                "x.ads.test q=4 dev=3 L0/R2/C0/B2/D0 by=Rule//5/ads.test",
                "up.test q=2 dev=1 L0/R0/C0/B2/D0 by=Upstream///",
                "fine.test q=1 dev=1 L0/R0/C1/B0/D0 by=///",
            ],
            await BlocksAsync(Everything)
        );
        Assert.Equal(
            ["x.ads.test q=1 dev=1 L0/R0/C0/B1/D0 by=List/3//||ads.test^"],
            await BlocksAsync(Everything with { Domain = "ads.test", To = Noon.AddSeconds(30) })
        );
        Assert.Equal(
            ["x.ads.test q=2 dev=1 L0/R2/C0/B0/D0 by=///"],
            await BlocksAsync(Everything with { Domain = "ads.test", Result = QueryResult.Resolved })
        );

        await rig.History.SetOptionsAsync(rig.History.Options with { HideAddresses = true }, ct);
        DateTime later = Noon.AddHours(1);
        rig.Record(Query(later, ClientA, "hidden.test", DnsServerResponseType.Recursive));
        rig.Record(Query(later.AddSeconds(1), ClientA, "hidden.test", DnsServerResponseType.Recursive));
        rig.Record(Query(later.AddSeconds(2), ClientB, "hidden.test", DnsServerResponseType.Recursive));
        rig.Record(Query(later.AddSeconds(3), Stranger, "hidden.test", DnsServerResponseType.Recursive));
        Assert.Equal(
            ["hidden.test q=4 dev=3 L0/R4/C0/B0/D0 by=///"],
            await BlocksAsync(Everything with { Domain = "hidden.test" })
        );

        async Task<List<string>> BlocksAsync(QueryFilter filter) =>
        [
            .. (await rig.History.DomainsAsync(filter, null, 100, ct)).Items.Select(
                static row => row.Name + " q=" + row.Queries + " dev=" + row.Devices + " L" + row.Local + "/R"
                    + row.Resolved + "/C" + row.Cached + "/B" + row.Blocked + "/D" + row.Dropped + " by="
                    + (BlockedBy?)row.BlockedSource + "/" + row.BlockedListId + "/" + row.BlockedRuleId + "/"
                    + row.BlockedRule
            ),
        ];
    }

    /// <summary>
    /// Queries for several names, by two known devices and two other clients, over half an hour, with every result,
    /// two types, two protocols, a failure, blocks by a list and a rule, and a name asked again after its block.
    /// </summary>
    private static void RecordMixedQueries(Rig rig)
    {
        const string otherStranger = "198.51.100.8";
        BlockingVerdict byList = new(true, BlockingSource.List, null, 3, "||ads.test^");
        BlockingVerdict byRule = new(true, BlockingSource.Rule, 5, null, "ad.example.com");
        DnsResourceRecordType aaaa = DnsResourceRecordType.AAAA;
        DnsTransportProtocol tcp = DnsTransportProtocol.Tcp;
        DnsResponseCode ok = DnsResponseCode.NoError;
        DnsServerResponseType blockedHere = DnsServerResponseType.Blocked;
        DnsServerResponseType cached = DnsServerResponseType.Cached;
        DnsServerResponseType resolved = DnsServerResponseType.Recursive;

        rig.Record(Query(Noon, ClientA, "example.com", DnsServerResponseType.Authoritative));
        rig.Record(Query(Noon.AddMinutes(1), ClientA, "ad.example.com", blockedHere, blocked: byList));
        rig.Record(Query(Noon.AddMinutes(2), ClientB, "ad.example.com", blockedHere, blocked: byRule));
        rig.Record(Query(Noon.AddMinutes(3), ClientB, "deep.ad.example.com", DnsServerResponseType.Recursive));
        rig.Record(Query(Noon.AddMinutes(4), Stranger, "ad.example.com", DnsServerResponseType.Cached));
        rig.Record(Query(Noon.AddMinutes(5), ClientA, "cdn.example.com", DnsServerResponseType.Cached, ok, aaaa, tcp));
        rig.Record(Query(Noon.AddMinutes(6), ClientB, "cdn.example.com", DnsServerResponseType.Cached));
        rig.Record(
            Query(
                Noon.AddMinutes(7),
                otherStranger,
                "other.test",
                DnsServerResponseType.Recursive,
                DnsResponseCode.ServerFailure
            )
        );
        rig.Record(Query(Noon.AddMinutes(8), ClientA, "other.test", DnsServerResponseType.Recursive));
        rig.Record(Query(Noon.AddMinutes(9), ClientB, "other.test", DnsServerResponseType.Recursive, ok, aaaa));
        rig.Record(Query(Noon.AddMinutes(10), ClientA, "ad.example.com", DnsServerResponseType.Recursive));
        rig.Record(Dropped(Noon.AddMinutes(12), Stranger, "dropped.test"));
        rig.Record(Query(Noon.AddMinutes(15), ClientA, "notexample.com", cached, ok, protocol: tcp));
        rig.Record(Query(Noon.AddMinutes(18), ClientB, "ad.example.com", DnsServerResponseType.UpstreamBlocked));
        rig.Record(Query(Noon.AddMinutes(21), ClientA, "cdn.example.com", DnsServerResponseType.Cached, ok, aaaa));
        rig.Record(
            Query(Noon.AddMinutes(25), otherStranger, "x.other.test", DnsServerResponseType.Blocked, blocked: byList)
        );
        rig.Record(Query(Noon.AddMinutes(28), ClientB, "example.com", resolved, ok, protocol: tcp));
    }

    /// <summary>Listed rows grouped by name as <see cref="QueryHistory.DomainsAsync"/> should group them.</summary>
    private static List<string> Grouped(IEnumerable<QueryRow> rows) =>
    [
        .. rows.GroupBy(static row => row.Name, StringComparer.Ordinal)
            .Select(
                static group =>
                {
                    QueryRow? block = group.Where(static row => row.Result == (long)QueryResult.Blocked)
                        .MaxBy(static row => row.Id);
                    long Count(QueryResult result) => group.Count(row => row.Result == (long)result);
                    string text = DomainText(
                        group.Key,
                        group.Count(),
                        group.Select(static row => row.DeviceId ?? row.Client).Distinct(StringComparer.Ordinal).Count(),
                        group.Min(static row => row.At).ToUnixTimeMilliseconds(),
                        group.Max(static row => row.At).ToUnixTimeMilliseconds(),
                        [
                            Count(QueryResult.Local), Count(QueryResult.Resolved), Count(QueryResult.Cached),
                            Count(QueryResult.Blocked), Count(QueryResult.Dropped),
                        ],
                        block?.BlockedSource,
                        block?.BlockedListId,
                        block?.BlockedRuleId,
                        block?.BlockedRule
                    );
                    return (group.Key, Count: group.Count(), text);
                }
            )
            .OrderByDescending(static entry => entry.Count)
            .ThenBy(static entry => entry.Key, StringComparer.Ordinal)
            .Select(static entry => entry.text),
    ];

    private static string DescribeDomain(QueryDomainRow row) =>
        DomainText(
            row.Name,
            row.Queries ?? -1,
            row.Devices ?? -1,
            row.FirstAt ?? -1,
            row.LastAt ?? -1,
            [row.Local ?? -1, row.Resolved ?? -1, row.Cached ?? -1, row.Blocked ?? -1, row.Dropped ?? -1],
            row.BlockedSource,
            row.BlockedListId,
            row.BlockedRuleId,
            row.BlockedRule
        );

    private static string DomainText(
        string name,
        long queries,
        long devices,
        long firstAt,
        long lastAt,
        long[] byResult,
        long? source,
        long? listId,
        long? ruleId,
        string? rule
    ) =>
        name + " q=" + queries + " dev=" + devices + " " + firstAt + ".." + lastAt + " " + string.Join('/', byResult)
        + " by=" + (BlockedBy?)source + "/" + listId + "/" + ruleId + "/" + rule;

    private static readonly QueryFilter Everything = new(null, null, null, null, null, null, null, null);

    private static string Describe(QueryRow row) =>
        row.Name + " " + (QueryResult)row.Result + " dev=" + row.DeviceId + " client=" + row.Client + " "
        + (DnsResourceRecordType)row.Type + " " + (DnsResponseCode?)row.Rcode + " " + (DnsTransportProtocol)row.Protocol
        + " by=" + (BlockedBy?)row.BlockedSource + "/" + row.BlockedListId + "/" + row.BlockedRuleId
        + (row.BlockedRule is null ? "" : " " + row.BlockedRule);

    /// <summary>An answered query, with an A record answer when <paramref name="answer"/> is an address.</summary>
    /// <param name="validateName">False for a name no domain name check would pass, as a packet can still carry.
    /// </param>
    internal static AnsweredQuery Query(
        DateTime at,
        string client,
        string name,
        DnsServerResponseType responseType,
        DnsResponseCode rcode = DnsResponseCode.NoError,
        DnsResourceRecordType type = DnsResourceRecordType.A,
        DnsTransportProtocol protocol = DnsTransportProtocol.Udp,
        string? answer = null,
        BlockingVerdict? blocked = null,
        NameServerAddress? source = null,
        bool validateName = true
    )
    {
        DnsQuestionRecord[] question = [new(name, type, DnsClass.IN, validateName)];
        DnsDatagram request = new(1, false, DnsOpcode.StandardQuery, false, false, true, false, false, false,
            DnsResponseCode.NoError, question);
        if (blocked is BlockingVerdict verdict)
            request.Tag = new QueryTrace { Blocked = verdict };

        DnsResourceRecord[]? records = answer is null
            ? null
            : [new(name, DnsResourceRecordType.A, DnsClass.IN, 300, new DnsARecordData(IPAddress.Parse(answer)))];
        DnsDatagram response = new(1, true, DnsOpcode.StandardQuery, false, false, true, true, false, false, rcode,
            question, records);
        if (source is not null)
            response.SetMetadata(source);

        return new AnsweredQuery(
            at,
            request,
            new IPEndPoint(IPAddress.Parse(client), 5353),
            protocol,
            response,
            responseType,
            TimeSpan.FromMilliseconds(3)
        );
    }

    /// <summary>
    /// A query the server sent no answer to, after holding it 7 ms. With no name it was dropped before its question
    /// was read, as the rate limit drops one.
    /// </summary>
    internal static AnsweredQuery Dropped(
        DateTime at,
        string client,
        string? name = null,
        DnsResourceRecordType type = DnsResourceRecordType.A,
        DnsTransportProtocol protocol = DnsTransportProtocol.Udp
    )
    {
        DnsDatagram? request = name is null
            ? null
            : new DnsDatagram(1, false, DnsOpcode.StandardQuery, false, false, true, false, false, false,
                DnsResponseCode.NoError, [new DnsQuestionRecord(name, type, DnsClass.IN)]);

        return new AnsweredQuery(
            at,
            request,
            new IPEndPoint(IPAddress.Parse(client), 5353),
            protocol,
            null,
            DnsServerResponseType.Dropped,
            name is null ? TimeSpan.Zero : TimeSpan.FromMilliseconds(7)
        );
    }

    /// <summary>A query history on a folder of its own, where two addresses are known devices.</summary>
    private sealed class Rig : IAsyncDisposable
    {
        private readonly ConfigFolder? _owned;
        private readonly DataStore _data;
        private readonly LogManager _log;

        private Rig(
            ConfigFolder folder,
            ConfigFolder? owned,
            DataStore data,
            LogManager log,
            QueryHistory history,
            ManualTime time
        )
        {
            Folder = folder;
            _owned = owned;
            _data = data;
            _log = log;
            History = history;
            Time = time;
        }

        public ConfigFolder Folder { get; }

        public QueryHistory History { get; }

        public ManualTime Time { get; }

        /// <param name="folder">A folder the caller keeps; a new one, deleted with the rig, when null.</param>
        public static async Task<Rig> OpenAsync(ConfigFolder? folder = null)
        {
            ConfigFolder? owned = folder is null ? new ConfigFolder() : null;
            ConfigFolder used = folder ?? owned ?? throw new InvalidOperationException("No folder.");
            DataStore data = await DataStore.OpenAsync(used.Path, TestContext.Current.CancellationToken);
            LogManager log = new(false, used.Path);
            ManualTime time = new(ManualTime.WholeMillisecondNow());
            QueryHistory history = await QueryHistory.OpenAsync(
                data.History,
                data.Porter,
                await QueryHistory.ReadOptionsAsync(data.Porter, TestContext.Current.CancellationToken),
                log,
                static address => address.ToString() switch
                {
                    ClientA => DeviceA,
                    ClientB => DeviceB,
                    _ => null,
                },
                time,
                TestContext.Current.CancellationToken
            );

            return new Rig(used, owned, data, log, history, time);
        }

        public void Record(AnsweredQuery query) => History.Record(query);

        public async Task<IReadOnlyList<QueryRow>> RowsAsync() =>
            (await History.PageAsync(Everything, null, 100, TestContext.Current.CancellationToken)).Items;

        public async Task<List<string>> NamesAsync(QueryFilter filter) =>
            [
                .. (await History.PageAsync(filter, null, 100, TestContext.Current.CancellationToken)).Items
                    .Select(static row => row.Name),
            ];

        public async Task<long> TotalAsync(DateTime from, DateTime to) =>
            (await History.StatsAsync(
                new DateTimeOffset(DateTime.SpecifyKind(from, DateTimeKind.Utc)),
                new DateTimeOffset(DateTime.SpecifyKind(to, DateTimeKind.Utc)),
                TimeSpan.FromDays(1),
                null,
                TestContext.Current.CancellationToken
            )).Totals.Queries;

        public async ValueTask DisposeAsync()
        {
            await History.DisposeAsync();
            _data.Dispose();
            await _log.DisposeAsync();
            _owned?.Dispose();
        }
    }
}
