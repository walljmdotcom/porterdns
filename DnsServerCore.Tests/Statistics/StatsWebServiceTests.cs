using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using DnsServerCore.Api;
using DnsServerCore.Data;
using DnsServerCore.Tests.Auth;
using TechnitiumLibrary.Net.Dns;
using TechnitiumLibrary.Net.Dns.ResourceRecords;
using Xunit;
using static DnsServerCore.Tests.Statistics.StatsCharts;

namespace DnsServerCore.Tests.Statistics;

/// <summary>
/// The statistics through a running web service: a backup's stat files restore into history.db, the old API charts
/// them, a backup writes them out again, and deleting them empties the charts.
/// </summary>
public sealed class StatsWebServiceTests
{
    private static readonly DateTime Ten = DateTime.UtcNow.Date.AddDays(-3).AddHours(10);

    private static readonly StatCount Busy = new()
    {
        Queries = 12,
        NoError = 12,
        Recursive = 12,
        Clients = 1,
        Domains = [("example.test", 9), ("www.example.test", 3)],
        QueryTypes = [(DnsResourceRecordType.A, 12)],
        Protocols = [(DnsTransportProtocol.Udp, 12)],
        ClientHits = [("192.0.2.10", 12, 0)],
    };

    [Fact]
    public async Task ARestoredBackup_Charts_BacksUpAgain_AndIsDeleted()
    {
        await using WebServiceHarness web = await WebServiceHarness.StartAsync();
        string token = await web.AdminTokenAsync();
        string statFile = "stats/" + Ten.ToString("yyyyMMddHH", CultureInfo.InvariantCulture) + ".stat";

        using (MemoryStream backup = ZipOf(statFile, HourFile()))
            await RestoreStatsAsync(web, backup);

        Assert.Equal(12, await TotalQueriesAsync(web, token));

        JsonElement top = (await web.CallAsync(
            "/api/dashboard/stats/getTop",
            token,
            ("type", "Custom"),
            ("statsType", "TopDomains"),
            ("start", Iso(Ten)),
            ("end", Iso(Ten.AddHours(5)))
        )).EnsureOk().Response;
        Assert.Equal(
            ["example.test=9", "www.example.test=3"],
            top.GetProperty("topDomains").EnumerateArray().Select(
                static domain => domain.GetProperty("name").GetString() + "=" + domain.GetProperty("hits").GetInt64()
            )
        );

        using MemoryStream again = new();
        await web.WebService.BackupConfigAsync(
            again,
            authConfig: false,
            webServiceSettings: false,
            dnsSettings: false,
            logSettings: false,
            zones: false,
            allowedZones: false,
            blockedZones: false,
            blockLists: false,
            apps: false,
            scopes: false,
            stats: true,
            logs: false
        );

        again.Position = 0;
        using (ZipArchive zip = new(again, ZipArchiveMode.Read, leaveOpen: true))
            Assert.Equal([statFile], zip.Entries.Select(static entry => entry.FullName));

        (await web.CallAsync("/api/dashboard/stats/deleteAll", token)).EnsureOk();

        Assert.Equal(0, await TotalQueriesAsync(web, token));
        string configFolder = ((IApiHost)web.WebService).ConfigFolder;
        Assert.Empty(await AuthStore.RowsAsync(configFolder, "SELECT id FROM stat_periods", DatabaseName.History));
    }

    /// <summary>The queries the old API's chart counts over the five hours from ten.</summary>
    private static async Task<long> TotalQueriesAsync(WebServiceHarness web, string token)
    {
        JsonElement chart = (await web.CallAsync(
            "/api/dashboard/stats/get",
            token,
            ("type", "Custom"),
            ("utc", "true"),
            ("start", Iso(Ten)),
            ("end", Iso(Ten.AddHours(5)))
        )).EnsureOk().Response;

        return chart.GetProperty("stats").GetProperty("totalQueries").GetInt64();
    }

    private static Task<bool> RestoreStatsAsync(WebServiceHarness web, Stream backup) =>
        web.WebService.RestoreConfigAsync(
            backup,
            authConfig: false,
            webServiceSettings: false,
            dnsSettings: false,
            logSettings: false,
            zones: false,
            allowedZones: false,
            blockedZones: false,
            blockLists: false,
            apps: false,
            scopes: false,
            stats: true,
            logs: false,
            deleteExistingFiles: true
        );

    /// <summary>One hour's stat file as upstream writes it, with queries in one minute.</summary>
    private static byte[] HourFile()
    {
        using ConfigFolder scratch = new();
        UpstreamStatFiles.WriteHour(scratch, Ten, new Dictionary<int, StatCount> { [7] = Busy });
        return File.ReadAllBytes(Directory.GetFiles(scratch.PathOf("stats")).Single());
    }

    private static MemoryStream ZipOf(string name, byte[] bytes)
    {
        MemoryStream stream = new();
        using (ZipArchive zip = new(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            using Stream entry = zip.CreateEntry(name).Open();
            entry.Write(bytes);
        }

        stream.Position = 0;
        return stream;
    }
}
