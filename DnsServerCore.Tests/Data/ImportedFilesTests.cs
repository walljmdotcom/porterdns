using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using DnsServerCore.Data;
using DnsServerCore.Tests.Auth;
using DnsServerCore.Tests.Devices;
using DnsServerCore.Tests.Dhcp;
using DnsServerCore.Tests.EndToEnd;
using DnsServerCore.Tests.Fixtures;
using DnsServerCore.Tests.Statistics;
using TechnitiumLibrary.Net.Dns;
using Xunit;

namespace DnsServerCore.Tests.Data;

/// <summary>
/// Upstream's files leave the config folder for the imported folder once the databases hold what they held, and the
/// files the server still uses stay.
/// </summary>
public sealed class ImportedFilesTests
{
    private static readonly string[] Upstream =
    [
        "auth.config",
        "signin.config",
        "dns.config",
        "webservice.config",
        "log.config",
        "allowed.config",
        "blocked.config",
        "blocklist.config",
        "old.example.zone",
        "zones/example.test.zone",
        "scopes/Lan.scope",
        "stats/2026010112.stat",
        "stats/20260101.dstat",
    ];

    private static readonly string[] StillUsed =
    [
        "resetadmin.config",
        "porter.db",
        "console.pfx",
        "apps/Example/dnsApp.config",
        "blocklists/list.txt",
        "stats/notes.txt",
    ];

    [Fact]
    public async Task UpstreamsFiles_MoveToTheImportedFolder_AndTheRestStay()
    {
        using ConfigFolder folder = new();
        await using LogManager log = new(false, folder.Path);
        foreach (string file in Upstream.Concat(StillUsed))
            Write(folder, file, file);

        List<string> moved = ImportedFiles.MoveAside(folder.Path, log);

        Assert.Equal(Upstream.Order(StringComparer.Ordinal), moved.Select(Slashes).Order(StringComparer.Ordinal));
        foreach (string file in Upstream)
        {
            Assert.False(File.Exists(folder.PathOf(file)), file + " is still in the config folder.");
            Assert.Equal(file, await ReadAsync(Imported(folder, file)));
        }

        foreach (string file in StillUsed)
            Assert.True(File.Exists(folder.PathOf(file)), file + " was moved.");

        // The folders left empty go. The stats folder still holds a file that isn't upstream's.
        Assert.False(Directory.Exists(folder.PathOf("zones")));
        Assert.False(Directory.Exists(folder.PathOf("scopes")));
        Assert.True(Directory.Exists(folder.PathOf("stats")));
    }

    /// <summary>A file of a name already moved once is kept beside the first, not written over it.</summary>
    [Fact]
    public async Task AFileOfANameMovedBefore_IsKeptBesideTheFirst()
    {
        using ConfigFolder folder = new();
        await using LogManager log = new(false, folder.Path);

        Write(folder, "dns.config", "first");
        ImportedFiles.MoveAside(folder.Path, log);
        Write(folder, "dns.config", "second");
        Write(folder, "zones/example.test.zone", "zone");

        List<string> moved = ImportedFiles.MoveAside(folder.Path, log);

        Assert.Equal(["dns.config", "zones/example.test.zone"], moved.Select(Slashes));
        Assert.Equal("first", await ReadAsync(Imported(folder, "dns.config")));
        Assert.Equal("second", await ReadAsync(Imported(folder, "dns.config") + ".2"));
        Assert.Empty(ImportedFiles.MoveAside(folder.Path, log));
    }

    /// <summary>
    /// A first start on an upstream folder imports its files and moves them aside, and the next start runs on the
    /// databases alone, with the zone, the scope, and the statistics still there.
    /// </summary>
    [Fact]
    public async Task AStart_MovesWhatItImported_AndTheNextStartNeedsNoFiles()
    {
        using ConfigFolder folder = new();
        int httpPort = LoopbackPorts.Free();
        await WebServiceHarness.WriteConfigAsync(folder, httpPort, LoopbackPorts.Free(), null);

        Directory.CreateDirectory(folder.PathOf("zones"));
        Directory.CreateDirectory(folder.PathOf("scopes"));
        File.Copy(Fixture.PathOf("zones/fixture.test.zone"), folder.PathOf("zones/fixture.test.zone"));
        File.Copy(Fixture.PathOf("scopes/Fixture.scope"), folder.PathOf("scopes/Fixture.scope"));

        DateTime hour = DateTime.UtcNow.Date.AddDays(-2).AddHours(9);
        UpstreamStatFiles.WriteHour(
            folder,
            hour,
            new Dictionary<int, StatCount>
            {
                [3] = new StatCount { Queries = 7, NoError = 7, Protocols = [(DnsTransportProtocol.Udp, 7)] },
            }
        );

        string[] imported =
        [
            "dns.config",
            "webservice.config",
            "log.config",
            "zones/fixture.test.zone",
            "scopes/Fixture.scope",
            "stats/" + hour.ToString("yyyyMMddHH", System.Globalization.CultureInfo.InvariantCulture) + ".stat",
        ];

        for (int start = 1; start <= 2; start++)
        {
            await using DnsWebService webService = NewWebService(folder);
            await webService.StartAsync(throwIfBindFails: true);

            foreach (string file in imported)
            {
                Assert.False(File.Exists(folder.PathOf(file)), file + " is still there after start " + start + ".");
                Assert.True(File.Exists(Imported(folder, file)), file + " is not in the imported folder.");
                Assert.False(File.Exists(Imported(folder, file) + ".2"), file + " was moved twice.");
            }

            DnsServerCore.Dns.DnsServer dns = WebServiceHarness.DnsServerOf(webService);
            Assert.NotNull(dns.AuthZoneManager.GetAuthZoneInfo("fixture.test"));
            Assert.Equal(["Fixture"], await ScopeStore.NamesAsync(folder.Path));
            List<object?[]> queries = await AuthStore.RowsAsync(
                folder.Path,
                "SELECT sum(queries) FROM stat_periods",
                DatabaseName.History
            );
            Assert.Equal(7L, queries[0][0]);

            await webService.StopAsync();
        }
    }

    private static DnsWebService NewWebService(ConfigFolder folder) =>
        new(false, folder.Path)
        {
            ArpSource = new FakeArpSource(),
            VendorRegistryHttpHandler = FakeIeee.Unreachable,
            DhcpNetwork = new FakeDhcpNetwork(),
        };

    private static void Write(ConfigFolder folder, string file, string text)
    {
        string path = folder.PathOf(file);
        Directory.CreateDirectory(Path.GetDirectoryName(path) ?? folder.Path);
        File.WriteAllText(path, text);
    }

    private static Task<string> ReadAsync(string path) =>
        File.ReadAllTextAsync(path, TestContext.Current.CancellationToken);

    private static string Imported(ConfigFolder folder, string file) =>
        Path.Combine(folder.PathOf(ImportedFiles.FolderName), file);

    private static string Slashes(string path) => path.Replace(Path.DirectorySeparatorChar, '/');
}
