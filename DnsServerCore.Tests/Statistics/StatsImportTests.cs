using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using DnsServerCore.Data;
using DnsServerCore.Statistics;
using DnsServerCore.Tests.Auth;
using TechnitiumLibrary.Net.Dns;
using TechnitiumLibrary.Net.Dns.ResourceRecords;
using Xunit;

namespace DnsServerCore.Tests.Statistics;

/// <summary>
/// Upstream's stat files are imported once into the 15-minute buckets: each minute into its bucket, and a day summary
/// into the day's first bucket only when none of the day's minutes is left.
/// </summary>
public sealed class StatsImportTests
{
    private const string Buckets = """
        SELECT start, device_id, local, cached, resolved, blocked, dropped, no_error, nx_domain, server_failure, refused
        FROM stat_buckets
        ORDER BY start
        """;

    private static readonly DateTime Day = DateTime.UtcNow.Date.AddDays(-3);
    private static readonly DateTime Ten = Day.AddHours(10);

    private static readonly StatCount Busy = new()
    {
        Queries = 12,
        NoError = 8,
        NxDomain = 2,
        ServerFailure = 1,
        Refused = 1,
        Authoritative = 2,
        Recursive = 6,
        Cached = 3,
        Blocked = 1,
        Dropped = 1,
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

    private static readonly StatCount DaySummary = new()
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
    /// Minutes 5 and 7 share a bucket and minute 40 has its own. The day before has only a summary, which becomes a
    /// bucket. The ten o'clock day has a summary too, left out since its minutes are there. A later start reads no
    /// stat file, not even a new one.
    /// </summary>
    [Fact]
    public async Task UpstreamStatFiles_ImportIntoTheBuckets_Once()
    {
        using ConfigFolder folder = new();
        WriteFiles(folder);

        await ImportAsync(folder);

        string[] expected =
        [
            Row(Day.AddDays(-1), 0, 100, 0, 0, 0, 100, 0, 0, 0),
            Row(Ten, 2, 5, 6, 1, 1, 10, 2, 1, 1),
            Row(Ten.AddMinutes(30), 0, 2, 0, 0, 0, 2, 0, 0, 0),
        ];
        Assert.Equal(expected, await RowsAsync(folder, Buckets));
        Assert.Equal(["1"], await RowsAsync(folder, "SELECT count(*) FROM stats_import"));

        UpstreamStatFiles.WriteHour(folder, Ten.AddHours(2), new Dictionary<int, StatCount> { [0] = Quiet });
        await ImportAsync(folder);

        Assert.Equal(expected, await RowsAsync(folder, Buckets));
    }

    /// <summary>
    /// A stat file cut short, one of noise, an empty day file, and one whose name is no time are passed over, and the
    /// rest import.
    /// </summary>
    [Fact]
    public async Task AStatFileThatCantBeRead_IsSkipped_AndTheRestImport()
    {
        using ConfigFolder folder = new();
        WriteFiles(folder);

        string stats = folder.PathOf("stats");
        string good = Path.Combine(stats, Ten.ToString("yyyyMMddHH", CultureInfo.InvariantCulture) + ".stat");
        byte[] bytes = await File.ReadAllBytesAsync(good, TestContext.Current.CancellationToken);

        await File.WriteAllBytesAsync(
            Path.Combine(stats, Ten.AddHours(1).ToString("yyyyMMddHH", CultureInfo.InvariantCulture) + ".stat"),
            bytes[..(bytes.Length / 2)],
            TestContext.Current.CancellationToken
        );
        await File.WriteAllBytesAsync(
            Path.Combine(stats, Ten.AddHours(2).ToString("yyyyMMddHH", CultureInfo.InvariantCulture) + ".stat"),
            [1, 2, 3, 4, 5, 6, 7, 8],
            TestContext.Current.CancellationToken
        );
        await File.WriteAllBytesAsync(
            Path.Combine(stats, Day.AddDays(-2).ToString("yyyyMMdd", CultureInfo.InvariantCulture) + ".dstat"),
            [],
            TestContext.Current.CancellationToken
        );
        File.Copy(good, Path.Combine(stats, "notes.stat"));

        await ImportAsync(folder);

        Assert.Equal(
            [
                Row(Day.AddDays(-1), 0, 100, 0, 0, 0, 100, 0, 0, 0),
                Row(Ten, 2, 5, 6, 1, 1, 10, 2, 1, 1),
                Row(Ten.AddMinutes(30), 0, 2, 0, 0, 0, 2, 0, 0, 0),
            ],
            await RowsAsync(folder, Buckets)
        );
        Assert.Equal(["1"], await RowsAsync(folder, "SELECT count(*) FROM stats_import"));
    }

    /// <summary>A folder with no stats folder imports nothing, and is marked as imported all the same.</summary>
    [Fact]
    public async Task NoStatFiles_ImportNothing_AndAreNotLookedForAgain()
    {
        using ConfigFolder folder = new();

        await ImportAsync(folder);
        WriteFiles(folder);
        await ImportAsync(folder);

        Assert.Empty(await RowsAsync(folder, Buckets));
        Assert.Equal(["1"], await RowsAsync(folder, "SELECT count(*) FROM stats_import"));
    }

    /// <summary>
    /// Ten o'clock with three minutes of queries, a summary of the same day, which its minutes outrank, and a summary
    /// of the day before.
    /// </summary>
    private static void WriteFiles(ConfigFolder folder)
    {
        UpstreamStatFiles.WriteHour(
            folder,
            Ten,
            new Dictionary<int, StatCount> { [5] = Busy, [7] = Quiet, [40] = Quiet }
        );
        UpstreamStatFiles.WriteDay(folder, Day, DaySummary);
        UpstreamStatFiles.WriteDay(folder, Day.AddDays(-1), DaySummary);
    }

    /// <summary>Opens history.db in the folder and imports, as a start of the web service does.</summary>
    private static async Task ImportAsync(ConfigFolder folder)
    {
        using DataStore data = await DataStore.OpenAsync(folder.Path, TestContext.Current.CancellationToken);
        LogManager log = new(false, folder.Path);
        try
        {
            await StatFileImport.ImportOnceAsync(data.History, folder.Path, log, TestContext.Current.CancellationToken);
        }
        finally
        {
            await log.DisposeAsync();
        }
    }

    /// <summary>
    /// A bucket as <see cref="RowsAsync"/> shows it: its start in Unix milliseconds, no device, and the counts in
    /// the table's order.
    /// </summary>
    private static string Row(DateTime start, params long[] counts) =>
        new DateTimeOffset(start).ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture) + "||"
        + string.Join('|', counts);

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
