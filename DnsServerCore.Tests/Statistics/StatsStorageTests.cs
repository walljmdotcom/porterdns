using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using DnsServerCore.ApplicationCommon;
using DnsServerCore.Data;
using DnsServerCore.Dns;
using DnsServerCore.HttpApi.Models;
using DnsServerCore.Tests.Auth;
using TechnitiumLibrary.Net.Dns;
using TechnitiumLibrary.Net.Dns.ResourceRecords;
using Xunit;
using static DnsServerCore.Tests.Statistics.StatsCharts;

namespace DnsServerCore.Tests.Statistics;

/// <summary>
/// The statistics live in history.db: upstream's stat files are imported once, each minute is written when it ends
/// and charts after a restart, a finished day is summed once, and deleting, the days to keep, and a backup all work
/// on the rows.
/// </summary>
public sealed class StatsStorageTests
{
    private const string Minutes = "stat_periods WHERE span_minutes = 1";
    private const string Days = "stat_periods WHERE span_minutes = 1440";

    private static readonly DateTime Today = DateTime.UtcNow.Date;
    private static readonly DateTime Day = Today.AddDays(-3);
    private static readonly DateTime Ten = Day.AddHours(10);

    private static readonly StatCount Busy = new()
    {
        Queries = 10,
        NoError = 8,
        NxDomain = 2,
        Recursive = 6,
        Cached = 3,
        Blocked = 1,
        Clients = 2,
        Domains = [("example.test", 5), ("www.example.test", 2)],
        BlockedDomains = [("ads.test", 1)],
        QueryTypes = [(DnsResourceRecordType.A, 8), (DnsResourceRecordType.AAAA, 2)],
        Protocols = [(DnsTransportProtocol.Udp, 9), (DnsTransportProtocol.Tcp, 1)],
        ClientHits = [("192.0.2.10", 8, 1), ("2001:db8::1", 1, 0)],
    };

    private static readonly StatCount Quiet = new()
    {
        Queries = 2,
        NoError = 2,
        Cached = 2,
        Clients = 1,
        Domains = [("example.test", 2)],
        QueryTypes = [(DnsResourceRecordType.A, 2)],
        Protocols = [(DnsTransportProtocol.Udp, 2)],
        ClientHits = [("192.0.2.10", 2, 0)],
    };

    private static readonly StatCount DayBefore = new()
    {
        Queries = 100,
        NoError = 100,
        Cached = 100,
        Clients = 40,
        Domains = [("yesterday.test", 100)],
        QueryTypes = [(DnsResourceRecordType.A, 100)],
        Protocols = [(DnsTransportProtocol.Udp, 100)],
        ClientHits = [("192.0.2.12", 100, 0)],
    };

    /// <summary>
    /// The first start writes each minute that has queries and each day summary as rows, with nothing lost. A later
    /// start reads no stat file, not even a new one.
    /// </summary>
    [Fact]
    public async Task UpstreamStatFiles_AreImportedOnce_WithNothingLost()
    {
        using ConfigFolder folder = new();
        WriteFiles(folder);

        await using (StatsRig first = await StatsRig.StartAsync(folder))
        {
            Assert.Equal(1, await first.NumberAsync("SELECT count(*) FROM stats_import"));
            Assert.Equal(2, await first.NumberAsync("SELECT count(*) FROM " + Minutes));
            Assert.Equal(1, await first.NumberAsync("SELECT count(*) FROM " + Days));

            Assert.Equal(
                [
                    Row(Day.AddDays(-1), 1440, 100, 100, 0, 0, 0, 0, 0, 100, 0, 0, 40),
                    Row(Ten.AddMinutes(5), 1, 10, 8, 0, 2, 0, 0, 6, 3, 1, 0, 2),
                    Row(Ten.AddMinutes(40), 1, 2, 2, 0, 0, 0, 0, 0, 2, 0, 0, 1),
                ],
                await RowsAsync(
                    folder,
                    """
                    SELECT starts_at, span_minutes, queries, no_error, server_failure, nx_domain, refused, authoritative
                        , recursive, cached, blocked, dropped, clients
                    FROM stat_periods
                    ORDER BY starts_at
                    """
                )
            );
            Assert.Equal(
                [
                    "0|example.test|5",
                    "0|example.test|2",
                    "0|www.example.test|2",
                    "0|yesterday.test|100",
                    "1|ads.test|1",
                ],
                await RowsAsync(
                    folder,
                    "SELECT blocked, name, hits FROM stat_domains ORDER BY blocked, name, hits DESC"
                )
            );
            Assert.Equal(
                ["1|100", "1|8", "1|2", "28|2"],
                await RowsAsync(folder, "SELECT type, hits FROM stat_query_types ORDER BY type, hits DESC")
            );
            Assert.Equal(
                ["0|100", "0|9", "0|2", "1|1"],
                await RowsAsync(folder, "SELECT protocol, hits FROM stat_protocols ORDER BY protocol, hits DESC")
            );
            Assert.Equal(
                ["C000020A|8|1", "C000020A|2|0", "C000020C|100|0", "20010DB8000000000000000000000001|1|0"],
                await RowsAsync(
                    folder,
                    """
                    SELECT hex(address), udp_hits, other_hits
                    FROM stat_clients
                    ORDER BY length(address), address, udp_hits DESC
                    """
                )
            );
        }

        UpstreamStatFiles.WriteHour(folder, Ten.AddHours(2), new Dictionary<int, StatCount> { [0] = Quiet });

        await using StatsRig second = await StatsRig.StartAsync(folder);
        Assert.Equal(2, await second.NumberAsync("SELECT count(*) FROM " + Minutes));

        DashboardStats byHour = await second.Stats.GetHourWiseStatsAsync(Ten, Ten.AddHours(2), utcFormat: true);
        Assert.Equal([12L, 0L, 0L], Total(byHour));
    }

    /// <summary>
    /// A stat file cut short, one of noise, and one whose name is no time are passed over, and the rest import.
    /// </summary>
    [Fact]
    public async Task AStatFileThatCantBeRead_IsSkipped_AndTheRestImport()
    {
        using ConfigFolder folder = new();
        WriteFiles(folder);

        string stats = folder.PathOf("stats");
        string good = Path.Combine(stats, FileName(Ten) + ".stat");
        byte[] bytes = await File.ReadAllBytesAsync(good, TestContext.Current.CancellationToken);

        await File.WriteAllBytesAsync(
            Path.Combine(stats, FileName(Ten.AddHours(1)) + ".stat"),
            bytes[..(bytes.Length / 2)],
            TestContext.Current.CancellationToken
        );
        await File.WriteAllBytesAsync(
            Path.Combine(stats, FileName(Ten.AddHours(2)) + ".stat"),
            [1, 2, 3, 4, 5, 6, 7, 8],
            TestContext.Current.CancellationToken
        );
        await File.WriteAllBytesAsync(
            Path.Combine(stats, Day.AddDays(-2).ToString("yyyyMMdd", CultureInfo.InvariantCulture) + ".dstat"),
            [],
            TestContext.Current.CancellationToken
        );
        File.Copy(good, Path.Combine(stats, "notes.stat"));

        await using StatsRig rig = await StatsRig.StartAsync(folder);

        Assert.Equal(1, await rig.NumberAsync("SELECT count(*) FROM stats_import"));
        Assert.Equal(2, await rig.NumberAsync("SELECT count(*) FROM " + Minutes));
        Assert.Equal(1, await rig.NumberAsync("SELECT count(*) FROM " + Days));
    }

    /// <summary>
    /// Queries counted in a minute are rows in history.db once upkeep closes the minute, and a restarted server
    /// charts them.
    /// </summary>
    [Fact]
    public async Task AMinutesQueries_AreWrittenWhenItEnds_AndChartAfterARestart()
    {
        using ConfigFolder folder = new();
        DateTime started = DateTime.UtcNow;
        DateTime from = started.AddTicks(-(started.Ticks % TimeSpan.TicksPerMinute));

        await using (StatsRig first = await StatsRig.StartAsync(folder))
        {
            StatsManager stats = first.Stats;
            AnsweredQueryQueue queries = first.Queries;
            const DnsResponseCode NoError = DnsResponseCode.NoError;
            const DnsResponseCode NxDomain = DnsResponseCode.NxDomain;

            Queue(queries, "Example.test", DnsResourceRecordType.A, NoError, Recursive, "192.0.2.10");
            Queue(queries, "example.test", DnsResourceRecordType.A, NoError, Cached, "192.0.2.10", Tcp);
            Queue(queries, "ads.test", DnsResourceRecordType.A, NoError, Blocked, "192.0.2.11");
            Queue(queries, "missing.test", DnsResourceRecordType.AAAA, NxDomain, Authoritative, "192.0.2.11");
            await CountedAsync(queries, 4);

            Assert.Equal(0, await first.NumberAsync("SELECT count(*) FROM " + Minutes));

            // Two minutes on, the minutes the queries fell in have ended.
            await stats.MaintainAsync(DateTime.UtcNow.AddMinutes(2));

            Assert.Equal(4, await first.NumberAsync("SELECT sum(queries) FROM " + Minutes));
            Assert.Equal(
                ["0|example.test|2", "1|ads.test|1"],
                await RowsAsync(
                    folder,
                    "SELECT blocked, name, sum(hits) FROM stat_domains GROUP BY blocked, name ORDER BY blocked, name"
                )
            );
        }

        await using StatsRig second = await StatsRig.StartAsync(folder);
        DashboardStats chart = await second.Stats.GetMinuteWiseStatsAsync(from, from.AddMinutes(3), utcFormat: true);

        Assert.Equal(4, chart.Stats?.TotalQueries);
        Assert.Equal(3, chart.Stats?.TotalNoError);
        Assert.Equal(1, chart.Stats?.TotalNxDomain);
        Assert.Equal(1, chart.Stats?.TotalAuthoritative);
        Assert.Equal(1, chart.Stats?.TotalRecursive);
        Assert.Equal(1, chart.Stats?.TotalCached);
        Assert.Equal(1, chart.Stats?.TotalBlocked);
        Assert.Equal(2, chart.Stats?.TotalClients);
        Assert.Equal(["example.test=2"], Top(chart.TopDomains));
        Assert.Equal(["ads.test=1"], Top(chart.TopBlockedDomains));
        Assert.Equal(["192.0.2.10=2", "192.0.2.11=2"], Top(chart.TopClients).Order(StringComparer.Ordinal));
        Assert.Equal(["A=3", "AAAA=1"], Pairs(chart.QueryTypeChartData));
        Assert.Equal(["Udp=3", "Tcp=1"], Pairs(chart.ProtocolTypeChartData));
    }

    [Fact]
    public async Task StatisticsKeptInMemory_AreNotWritten()
    {
        await using StatsRig rig = await StatsRig.StartAsync(static _ => { });
        rig.Stats.EnableInMemoryStats = true;

        Queue(rig.Queries, "example.test", DnsResourceRecordType.A, DnsResponseCode.NoError, Recursive, "192.0.2.10");
        await CountedAsync(rig.Queries, 1);
        await rig.Stats.MaintainAsync(DateTime.UtcNow.AddMinutes(2));

        Assert.Equal(0, await rig.NumberAsync("SELECT count(*) FROM stat_periods"));
    }

    /// <summary>
    /// A chart by the day sums a day with no summary from its minutes. A day that is over keeps the sum as its
    /// summary. The day still going doesn't, since its sum would miss the rest of the day.
    /// </summary>
    [Fact]
    public async Task AFinishedDay_IsSummedOnce_AndTheDayStillGoingEachTime()
    {
        await using StatsRig rig = await StatsRig.StartAsync(
            static folder =>
            {
                WriteFiles(folder);
                UpstreamStatFiles.WriteHour(folder, Today, new Dictionary<int, StatCount> { [0] = Quiet });
            }
        );

        DashboardStats byDay = await rig.Stats.GetDayWiseStatsAsync(Day.AddDays(-1), Today, utcFormat: true);
        Assert.Equal([100L, 12L, 0L, 0L, 2L], Total(byDay));

        Assert.Equal(
            [Row(Day.AddDays(-1), 100), Row(Day, 12)],
            await RowsAsync(rig.Folder, "SELECT starts_at, queries FROM " + Days + " ORDER BY starts_at")
        );
        Assert.Equal(
            2,
            await rig.NumberAsync(
                "SELECT count(*) FROM stat_domains WHERE blocked = 0 AND period_id = (SELECT max(id) FROM " + Days + ")"
            )
        );
    }

    [Fact]
    public async Task DeletingAllStatistics_EmptiesHistoryDb_AndARestartImportsNothingAgain()
    {
        using ConfigFolder folder = new();
        WriteFiles(folder);

        await using (StatsRig first = await StatsRig.StartAsync(folder))
        {
            await first.Stats.DeleteAllStatsAsync();

            foreach (string table in (string[])["periods", "domains", "query_types", "protocols", "clients"])
                Assert.Equal(0, await first.NumberAsync("SELECT count(*) FROM stat_" + table));

            DashboardStats byHour = await first.Stats.GetHourWiseStatsAsync(Ten, Ten, utcFormat: true);
            Assert.Equal([0L], Total(byHour));
        }

        await using StatsRig second = await StatsRig.StartAsync(folder);
        Assert.Equal(0, await second.NumberAsync("SELECT count(*) FROM stat_periods"));
    }

    [Fact]
    public async Task StatisticsOlderThanTheDaysToKeep_AreDeleted()
    {
        await using StatsRig rig = await StatsRig.StartAsync(
            static folder =>
            {
                WriteFiles(folder);
                UpstreamStatFiles.WriteHour(folder, Today, new Dictionary<int, StatCount> { [0] = Quiet });
                UpstreamStatFiles.WriteDay(folder, Today.AddDays(-1), DayBefore);
            }
        );

        rig.Stats.MaxStatFileDays = 2;
        await rig.Stats.DeleteOldStatsAsync();

        Assert.Equal(
            [Row(Today.AddDays(-1), 1440), Row(Today, 1)],
            await RowsAsync(rig.Folder, "SELECT starts_at, span_minutes FROM stat_periods ORDER BY starts_at")
        );
        Assert.Equal(1, await rig.NumberAsync("SELECT count(*) FROM stat_clients WHERE udp_hits = 2"));
        Assert.Equal(2, await rig.NumberAsync("SELECT count(*) FROM stat_clients"));
    }

    /// <summary>
    /// A backup holds upstream's stat files made from the rows, and restoring them into another server gives the same
    /// charts.
    /// </summary>
    [Fact]
    public async Task ABackupsStatFiles_RestoreToTheSameCharts()
    {
        await using StatsRig source = await StatsRig.StartAsync(WriteFiles);

        List<(string Name, byte[] Bytes)> files =
            await source.Stats.BackupStatFilesAsync(TestContext.Current.CancellationToken)
                .ToListAsync(TestContext.Current.CancellationToken);

        Assert.Equal(
            [FileName(Ten) + ".stat", Day.AddDays(-1).ToString("yyyyMMdd", CultureInfo.InvariantCulture) + ".dstat"],
            files.Select(static file => file.Name)
        );

        await using StatsRig target = await StatsRig.StartAsync(
            static folder => UpstreamStatFiles.WriteHour(
                folder,
                Ten.AddHours(1),
                new Dictionary<int, StatCount> { [0] = Quiet }
            )
        );

        await target.Stats.RestoreStatsAsync(
            files.Select(static file => (file.Name, (Func<Stream>)(() => new MemoryStream(file.Bytes, false)))),
            deleteExisting: true
        );

        DashboardStats before = await source.Stats.GetDayWiseStatsAsync(Day.AddDays(-1), Day, utcFormat: true);
        DashboardStats after = await target.Stats.GetDayWiseStatsAsync(Day.AddDays(-1), Day, utcFormat: true);
        Assert.Equal([100L, 12L], Total(after));
        Assert.Equal(Top(before.TopDomains), Top(after.TopDomains));
        Assert.Equal(Top(before.TopClients), Top(after.TopClients));
        Assert.Equal(Pairs(before.QueryTypeChartData), Pairs(after.QueryTypeChartData));

        // The hour the target had before the restore went with deleteExisting.
        DashboardStats byHour = await target.Stats.GetHourWiseStatsAsync(Ten, Ten.AddHours(1), utcFormat: true);
        Assert.Equal([12L, 0L], Total(byHour));
    }

    private const DnsServerResponseType Recursive = DnsServerResponseType.Recursive;
    private const DnsServerResponseType Cached = DnsServerResponseType.Cached;
    private const DnsServerResponseType Blocked = DnsServerResponseType.Blocked;
    private const DnsServerResponseType Authoritative = DnsServerResponseType.Authoritative;
    private const DnsTransportProtocol Tcp = DnsTransportProtocol.Tcp;

    /// <summary>One hour of the day three days back, with two minutes of queries, and a summary of the day before.
    /// </summary>
    private static void WriteFiles(ConfigFolder folder)
    {
        UpstreamStatFiles.WriteHour(folder, Ten, new Dictionary<int, StatCount> { [5] = Busy, [40] = Quiet });
        UpstreamStatFiles.WriteDay(folder, Day.AddDays(-1), DayBefore);
    }

    /// <summary>Queues one answered query, as the DNS server does after it answers.</summary>
    private static void Queue(
        AnsweredQueryQueue stats,
        string name,
        DnsResourceRecordType type,
        DnsResponseCode responseCode,
        DnsServerResponseType how,
        string client,
        DnsTransportProtocol protocol = DnsTransportProtocol.Udp
    )
    {
        DnsQuestionRecord[] question = [new DnsQuestionRecord(name, type, DnsClass.IN)];
        DnsDatagram request = new(
            1,
            false,
            DnsOpcode.StandardQuery,
            false,
            false,
            true,
            false,
            false,
            false,
            DnsResponseCode.NoError,
            question
        );
        DnsDatagram response = new(
            1,
            true,
            DnsOpcode.StandardQuery,
            false,
            false,
            true,
            true,
            false,
            false,
            responseCode,
            question
        )
        {
            Tag = how,
        };

        stats.Enqueue(request, new IPEndPoint(IPAddress.Parse(client), 5353), protocol, response, false);
    }

    /// <summary>Waits until the counters have taken that many queued queries.</summary>
    private static async Task CountedAsync(AnsweredQueryQueue stats, long queries)
    {
        DateTime giveUp = DateTime.UtcNow.AddSeconds(10);
        while (stats.Handled < queries)
        {
            Assert.True(DateTime.UtcNow < giveUp, "The statistics didn't count the queued queries.");
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }
    }

    private static string FileName(DateTime hour) => hour.ToString("yyyyMMddHH", CultureInfo.InvariantCulture);

    /// <summary>A row as <see cref="RowsAsync"/> shows it, with a leading time as Unix milliseconds.</summary>
    private static string Row(DateTime startsAt, params long[] numbers) =>
        string.Join('|', numbers.Prepend(new DateTimeOffset(startsAt).ToUnixTimeMilliseconds()));

    /// <summary>Each row history.db answers, its values joined by a bar.</summary>
    private static async Task<List<string>> RowsAsync(ConfigFolder folder, string sql) =>
        [
            .. (await AuthStore.RowsAsync(folder.Path, sql, DatabaseName.History)).Select(
                static row => string.Join(
                    '|',
                    row.Select(static value => Convert.ToString(value, CultureInfo.InvariantCulture))
                )
            ),
        ];

}
