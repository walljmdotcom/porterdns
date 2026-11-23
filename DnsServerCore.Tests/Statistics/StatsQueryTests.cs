using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using DnsServerCore.Dns;
using DnsServerCore.HttpApi.Models;
using DnsServerCore.Tests.Config;
using TechnitiumLibrary.Net.Dns;
using TechnitiumLibrary.Net.Dns.ResourceRecords;
using Xunit;
using static DnsServerCore.Tests.Statistics.StatsCharts;

namespace DnsServerCore.Tests.Statistics;

/// <summary>
/// The charts and top lists the server answers for a span of minutes, hours, or days, over statistics upstream
/// 15.6.2 wrote: two hours of one day, and the day before as a day's summary.
/// </summary>
public sealed class StatsQueryTests
{
    private static readonly DateTime Day = DateTime.UtcNow.Date.AddDays(-3);
    private static readonly DateTime Ten = Day.AddHours(10);
    private static readonly DateTime Eleven = Day.AddHours(11);

    private static readonly StatCount FiveAfterTen = new()
    {
        Queries = 10,
        NoError = 7,
        ServerFailure = 1,
        NxDomain = 1,
        Refused = 1,
        Authoritative = 2,
        Recursive = 3,
        Cached = 4,
        Blocked = 1,
        Clients = 2,
        Domains = [("example.test", 5), ("www.example.test", 2)],
        BlockedDomains = [("ads.test", 1)],
        QueryTypes = [(DnsResourceRecordType.A, 8), (DnsResourceRecordType.AAAA, 2)],
        Protocols = [(DnsTransportProtocol.Udp, 9), (DnsTransportProtocol.Tcp, 1)],
        ClientHits = [("192.0.2.10", 8, 1), ("2001:db8::1", 1, 0)],
    };

    private static readonly StatCount TwoToEleven = new()
    {
        Queries = 4,
        NoError = 4,
        Recursive = 4,
        Clients = 1,
        Domains = [("example.test", 3), ("other.test", 1)],
        QueryTypes = [(DnsResourceRecordType.A, 4)],
        Protocols = [(DnsTransportProtocol.Udp, 4)],
        ClientHits = [("192.0.2.10", 4, 0)],
    };

    private static readonly StatCount OneToEleven = new()
    {
        Queries = 1,
        NoError = 1,
        Cached = 1,
        Clients = 1,
        Domains = [("late.test", 1)],
        QueryTypes = [(DnsResourceRecordType.A, 1)],
        Protocols = [(DnsTransportProtocol.Udp, 1)],
        ClientHits = [("192.0.2.10", 1, 0)],
    };

    private static readonly StatCount Eleven0 = new()
    {
        Queries = 6,
        NxDomain = 5,
        Cached = 5,
        Dropped = 1,
        Clients = 1,
        QueryTypes = [(DnsResourceRecordType.TXT, 5)],
        Protocols = [(DnsTransportProtocol.Udp, 6)],
        ClientHits = [("192.0.2.11", 5, 0)],
    };

    // A day's summary lists its top clients only, so its count of clients can pass those it lists.
    private static readonly StatCount DayBefore = new()
    {
        Queries = 100,
        NoError = 90,
        NxDomain = 10,
        Authoritative = 20,
        Recursive = 30,
        Cached = 40,
        Blocked = 10,
        Clients = 40,
        Domains = [("example.test", 50), ("yesterday.test", 30)],
        BlockedDomains = [("ads.test", 10)],
        QueryTypes = [(DnsResourceRecordType.A, 100)],
        Protocols = [(DnsTransportProtocol.Udp, 100)],
        ClientHits = [("192.0.2.10", 60, 0), ("192.0.2.12", 40, 0)],
    };

    /// <summary>
    /// A chart by the minute puts each minute in the bucket labelled with the minute's end, so a span from 10:00 to
    /// 10:59 runs from the minute before 10:00 through 10:58.
    /// </summary>
    [Fact]
    public async Task AChartByTheMinute_HasABucketForEachMinute_LabelledWithItsEnd()
    {
        await using StatsRig rig = await StatsRig.StartAsync(WriteFiles);

        DashboardStats stats = await rig.Stats.GetMinuteWiseStatsAsync(Ten, Ten.AddMinutes(59), utcFormat: true);

        string[] labels = Labels(stats);
        Assert.Equal(60, labels.Length);
        Assert.Equal(Iso(Ten), labels[0]);
        Assert.Equal(Iso(Ten.AddMinutes(59)), labels[59]);

        long[] total = Of(stats,"Total");
        Assert.Equal(10, total[6]);
        Assert.Equal(4, total[59]);
        Assert.Equal(14, total.Sum());
        Assert.Equal(1, Of(stats,"Server Failure")[6]);
        Assert.Equal(4, Of(stats,"Recursive")[59]);
        Assert.Equal(2, Of(stats,"Clients")[6]);

        Assert.Equal(14, stats.Stats?.TotalQueries);
        Assert.Equal(11, stats.Stats?.TotalNoError);
        Assert.Equal(2, stats.Stats?.TotalClients);
        Assert.Equal(["example.test=8", "www.example.test=2", "other.test=1"], Top(stats.TopDomains));
        Assert.Equal(["ads.test=1"], Top(stats.TopBlockedDomains));
        Assert.Equal(["192.0.2.10=13", "2001:db8::1=1"], Top(stats.TopClients));
    }

    [Fact]
    public async Task AChartByTheHour_SumsEachHoursMinutes()
    {
        await using StatsRig rig = await StatsRig.StartAsync(WriteFiles);

        DashboardStats stats = await rig.Stats.GetHourWiseStatsAsync(Ten, Eleven, utcFormat: true);

        string[] labels = Labels(stats);
        Assert.Equal([Iso(Eleven), Iso(Eleven.AddHours(1))], labels);
        Assert.Equal([15L, 6L], Of(stats,"Total"));
        Assert.Equal([12L, 0L], Of(stats,"No Error"));
        Assert.Equal([1L, 5L], Of(stats,"NX Domain"));
        Assert.Equal([1L, 0L], Of(stats,"Refused"));
        Assert.Equal([2L, 0L], Of(stats,"Authoritative"));
        Assert.Equal([5L, 5L], Of(stats,"Cached"));
        Assert.Equal([1L, 0L], Of(stats,"Blocked"));
        Assert.Equal([0L, 1L], Of(stats,"Dropped"));
        Assert.Equal([2L, 1L], Of(stats,"Clients"));

        Assert.Equal(21, stats.Stats?.TotalQueries);
        Assert.Equal(3, stats.Stats?.TotalClients);

        Assert.Equal(
            ["Authoritative=2", "Recursive=7", "Cached=10", "Blocked=1", "Dropped=1"],
            Pairs(stats.QueryResponseChartData)
        );
        Assert.Equal(["A=13", "TXT=5", "AAAA=2"], Pairs(stats.QueryTypeChartData));
        Assert.Equal(["Udp=20", "Tcp=1"], Pairs(stats.ProtocolTypeChartData));
    }

    /// <summary>A day with a summary is read from it. A day without one is summed from its hours.</summary>
    [Fact]
    public async Task AChartByTheDay_ReadsADaysSummary_OrSumsItsHours()
    {
        await using StatsRig rig = await StatsRig.StartAsync(WriteFiles);

        DashboardStats stats = await rig.Stats.GetDayWiseStatsAsync(Day.AddDays(-2), Day, utcFormat: true);

        string[] labels = Labels(stats);
        Assert.Equal([Iso(Day.AddDays(-2)), Iso(Day.AddDays(-1)), Iso(Day)], labels);
        Assert.Equal([0L, 100L, 21L], Of(stats,"Total"));
        Assert.Equal([0L, 40L, 3L], Of(stats,"Clients"));

        Assert.Equal(121, stats.Stats?.TotalQueries);
        Assert.Equal(11, stats.Stats?.TotalBlocked);

        // The total counts the clients the days list between them, not the 40 the summary counted.
        Assert.Equal(4, stats.Stats?.TotalClients);
        Assert.Equal(["example.test=58", "yesterday.test=30", "www.example.test=2"], Top(stats.TopDomains)[..3]);

        // The same again, now that the last day has been summed once.
        DashboardStats again = await rig.Stats.GetDayWiseStatsAsync(Day.AddDays(-2), Day, utcFormat: true);
        Assert.Equal([0L, 100L, 21L], Total(again));
        Assert.Equal(Top(stats.TopClients), Top(again.TopClients));
    }

    [Fact]
    public async Task TopLists_AreSortedByHits_AndCutToTheLimit()
    {
        await using StatsRig rig = await StatsRig.StartAsync(WriteFiles);
        StatsManager stats = rig.Stats;

        const DashboardTopStatsType Clients = DashboardTopStatsType.TopClients;
        const DashboardTopStatsType Domains = DashboardTopStatsType.TopDomains;
        const DashboardTopStatsType Blocked = DashboardTopStatsType.TopBlockedDomains;
        DateTime dayBefore = Day.AddDays(-1);

        DashboardStats byHour = await stats.GetHourWiseTopStatsAsync(Ten, Eleven, Clients, 2);
        Assert.Equal(["192.0.2.10=14", "192.0.2.11=5"], Top(byHour.TopClients));

        byHour = await stats.GetHourWiseTopStatsAsync(Ten, Eleven, Domains, 10);
        Assert.Equal(
            ["example.test=8", "www.example.test=2", "late.test=1", "other.test=1"],
            Top(byHour.TopDomains).Order(Comparer<string>.Create(ByHitsThenName))
        );

        byHour = await stats.GetHourWiseTopStatsAsync(Ten, Eleven, Blocked, 10);
        Assert.Equal(["ads.test=1"], Top(byHour.TopBlockedDomains));

        DashboardStats byMinute = await stats.GetMinuteWiseTopStatsAsync(Ten, Ten.AddMinutes(10), Domains, 1);
        Assert.Equal(["example.test=5"], Top(byMinute.TopDomains));

        DashboardStats byDay = await stats.GetDayWiseTopStatsAsync(dayBefore, Day, Clients, 3);
        Assert.Equal(["192.0.2.10=74", "192.0.2.12=40", "192.0.2.11=5"], Top(byDay.TopClients));

        byDay = await stats.GetDayWiseTopStatsAsync(dayBefore, Day, Blocked, 3);
        Assert.Equal(["ads.test=11"], Top(byDay.TopBlockedDomains));
    }

    [Fact]
    public async Task ASpanWithNoStatistics_IsAllZeros()
    {
        await using StatsRig rig = await StatsRig.StartAsync(WriteFiles);
        DateTime quiet = Day.AddDays(-10);

        DashboardStats byHour = await rig.Stats.GetHourWiseStatsAsync(quiet, quiet.AddHours(2), utcFormat: true);
        Assert.Equal([0L, 0L, 0L], Total(byHour));
        Assert.Equal(0, byHour.Stats?.TotalQueries);
        Assert.Empty(byHour.TopDomains ?? []);

        DashboardStats byMinute = await rig.Stats.GetMinuteWiseStatsAsync(quiet, quiet.AddMinutes(4), utcFormat: true);
        Assert.Equal([0L, 0L, 0L, 0L, 0L], Total(byMinute));

        DashboardStats byDay = await rig.Stats.GetDayWiseStatsAsync(quiet, quiet.AddDays(1), utcFormat: true);
        Assert.Equal([0L, 0L], Total(byDay));
    }

    private static void WriteFiles(ConfigFolder folder)
    {
        UpstreamStatFiles.WriteHour(
            folder,
            Ten,
            new Dictionary<int, StatCount> { [5] = FiveAfterTen, [58] = TwoToEleven, [59] = OneToEleven }
        );
        UpstreamStatFiles.WriteHour(folder, Eleven, new Dictionary<int, StatCount> { [0] = Eleven0 });
        UpstreamStatFiles.WriteDay(folder, Day.AddDays(-1), DayBefore);
    }

    /// <summary>Entries with equal hits come back in no set order, so a comparison sorts them by name.</summary>
    private static int ByHitsThenName(string x, string y)
    {
        long xHits = long.Parse(x[(x.LastIndexOf('=') + 1)..], CultureInfo.InvariantCulture);
        long yHits = long.Parse(y[(y.LastIndexOf('=') + 1)..], CultureInfo.InvariantCulture);
        return xHits == yHits ? StringComparer.Ordinal.Compare(x, y) : yHits.CompareTo(xHits);
    }
}
