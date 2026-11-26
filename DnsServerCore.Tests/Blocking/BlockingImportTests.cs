using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using DnsServerCore.Blocking;
using DnsServerCore.Data;
using DnsServerCore.Tests.Fixtures;
using Xunit;

namespace DnsServerCore.Tests.Blocking;

/// <summary>
/// The blocking config upstream 15.6.2 wrote imports into porter.db once: the built-in allowed and blocked names and
/// block lists, and the Advanced Blocking app's groups with their lists and rules.
/// </summary>
public sealed class BlockingImportTests
{
    private const string Home = "http://192.0.2.1/";

    [Fact]
    public async Task UpstreamsBlocking_ImportsOnce_WithTheCatchAllGroupAsEveryone()
    {
        using ConfigFolder folder = new();
        foreach (string file in (string[])["allowed.config", "blocked.config", "blocklist.config"])
            File.Copy(Fixture.PathOf(file), folder.PathOf(file));

        Directory.CreateDirectory(folder.PathOf("apps/Advanced Blocking"));
        File.Copy(
            Fixture.PathOf("apps/advanced-blocking.config"),
            folder.PathOf("apps/Advanced Blocking/dnsApp.config")
        );

        // Another app's config, JSON or not, is not blocking's to read and must not stop the import.
        (string App, string Config)[] others = [("Other", "not json at all"), ("Third", """{"someOtherApp":true}""")];
        foreach ((string app, string config) in others)
        {
            Directory.CreateDirectory(folder.PathOf("apps/" + app));
            await File.WriteAllTextAsync(
                folder.PathOf("apps/" + app + "/dnsApp.config"),
                config,
                TestContext.Current.CancellationToken
            );
        }

        await using (BlockingManager first = await OpenAsync(folder))
        {
            Assert.Equal(12, first.UpdateIntervalHours);

            BlockingListView[] lists = [.. first.Lists()];
            Assert.Contains(lists, static l => (l.Source.Value == Home + "hosts.txt") && (l.Action == BlockingAction.Block));
            Assert.Contains(lists, static l => (l.Source.Value == Home + "plain.txt") && (l.Action == BlockingAction.Block));
            Assert.Contains(lists, static l => (l.Source.Value == Home + "allow.txt") && (l.Action == BlockingAction.Allow));
            Assert.Contains(lists, static l => l.Source.Value == Home + "adblock.txt");
            Assert.Contains(lists, static l => l.Source.Value == Home + "regex-block.txt");
            Assert.All(lists, static l => Assert.True(l.Enabled));
            Assert.Equal(lists.Length, lists.Select(static l => l.Source.Value).Distinct().Count());

            // "home" was the app's group for 0.0.0.0/0, so it is Everyone here, beside the built-in lists.
            BlockingGroupView[] groups = [.. first.Groups()];
            Assert.DoesNotContain(groups, static g => g.Name == "home");
            BlockingGroupView everyone = groups.Single(static g => g.BuiltIn);
            long hosts = lists.Single(static l => l.Source.Value == Home + "hosts.txt").Id;
            long plain = lists.Single(static l => l.Source.Value == Home + "plain.txt").Id;
            Assert.Contains(hosts, everyone.ListIds);
            Assert.Contains(plain, everyone.ListIds);
            Assert.Contains(groups, static g => g.Name == "kids");

            BlockingRuleView[] rules = [.. first.Rules()];
            string[] forEveryone =
            [
                .. rules.Where(static r => r.GroupId is null)
                    .Select(static r => r.Action + " " + r.Kind + " " + r.Value)
                    .Order(StringComparer.Ordinal),
            ];
            Assert.Contains("Allow Domain allowed.fixture.test", forEveryone);
            Assert.Contains("Allow Domain also-allowed.fixture.test", forEveryone);
            Assert.Contains("Block Domain blocked.fixture.test", forEveryone);
            Assert.Contains("Block Domain ads.blocked.fixture.test", forEveryone);
            Assert.Contains("Block Domain tracker.fixture.test", forEveryone);
            Assert.Contains(@"Block Pattern (?i)^ads\.", forEveryone);
            Assert.Contains(@"Allow Pattern (?i)^good\.", forEveryone);

            // The names both files listed are one rule each.
            Assert.Equal(forEveryone.Length, forEveryone.Distinct().Count());

            long kids = groups.Single(static g => g.Name == "kids").Id;
            Assert.All(rules.Where(r => r.GroupId == kids), static r => Assert.Equal("Imported", r.Comment));

            // The imported rules decide at once, before any list has downloaded.
            Assert.True(first.Decide("x.blocked.fixture.test", System.Net.IPAddress.Loopback).Blocked);
            Assert.True(first.Decide("ads.anything.test", System.Net.IPAddress.Loopback).Blocked);
            Assert.False(first.Decide("allowed.fixture.test", System.Net.IPAddress.Loopback).Blocked);
        }

        // A second start reads no file: a new one changes nothing.
        File.Delete(folder.PathOf("blocked.config"));
        await using BlockingManager second = await OpenAsync(folder);
        Assert.Contains(second.Rules(), static r => r.Value == "blocked.fixture.test");
    }

    [Fact]
    public async Task AFolderWithNoBlockingFiles_ImportsNothing_AndAFileThatCantBeReadFailsTheStart()
    {
        using ConfigFolder empty = new();
        await using (BlockingManager manager = await OpenAsync(empty))
        {
            Assert.Empty(manager.Lists());
            Assert.Empty(manager.Rules());
            Assert.Single(manager.Groups());
            Assert.Equal(24, manager.UpdateIntervalHours);
        }

        using ConfigFolder broken = new();
        await File.WriteAllBytesAsync(
            broken.PathOf("blocked.config"),
            [1, 2, 3],
            TestContext.Current.CancellationToken
        );
        InvalidDataException ex = await Assert.ThrowsAsync<InvalidDataException>(() => OpenAsync(broken));
        Assert.Contains("blocked.config", ex.Message, StringComparison.Ordinal);

        // Nothing was written, so fixing the file lets the next start import.
        File.Copy(Fixture.PathOf("blocked.config"), broken.PathOf("blocked.config"), overwrite: true);
        await using BlockingManager fixedUp = await OpenAsync(broken);
        Assert.Equal(2, fixedUp.Rules().Count);
    }

    /// <summary>
    /// DNS_SERVER_BLOCK_LIST_URLS on a first start reads as upstream's built-in list URLs did: each list is
    /// Everyone's, ! makes it a list of names to allow, # is a comment, and a URL that isn't http or https is left
    /// behind. Like the files, it is read once.
    /// </summary>
    [Fact]
    public async Task FirstStartListUrls_ImportOnceIntoEveryone()
    {
        using ConfigFolder folder = new();
        string[] urls =
        [
            Home + "hosts.txt",
            " !" + Home + "allow.txt ",
            "# a comment",
            "",
            "ftp://192.0.2.1/old.txt",
            Home + "hosts.txt",
        ];

        await using (BlockingManager first = await OpenAsync(folder, urls))
        {
            BlockingListView[] lists = [.. first.Lists().OrderBy(static l => l.Source.Value, StringComparer.Ordinal)];
            Assert.Equal([Home + "allow.txt", Home + "hosts.txt"], lists.Select(static l => l.Source.Value));
            Assert.Equal([BlockingAction.Allow, BlockingAction.Block], lists.Select(static l => l.Action));

            BlockingGroupView everyone = Assert.Single(first.Groups());
            Assert.Equal(lists.Select(static l => l.Id).Order(), everyone.ListIds.Order());
        }

        await using BlockingManager second = await OpenAsync(folder, [Home + "plain.txt"]);
        Assert.DoesNotContain(second.Lists(), static l => l.Source.Value == Home + "plain.txt");
    }

    /// <summary>
    /// Production's lists are files in its config folder's blocklists folder, named by file URL. Each becomes a list
    /// that reads that file by name from this config folder's blocklists folder, wherever the folder now is, keeping
    /// whether it blocks or allows. A file URL anywhere else is left behind.
    /// </summary>
    [Fact]
    public async Task FileUrlsIntoABlocklistsFolder_ImportAsLocalLists_AndOthersAreLeftBehind()
    {
        using ConfigFolder folder = new();
        Directory.CreateDirectory(folder.PathOf("apps/Advanced Blocking"));
        await File.WriteAllTextAsync(
            folder.PathOf("apps/Advanced Blocking/dnsApp.config"),
            """
            {
              "enableBlocking": true,
              "blockListUrlUpdateIntervalHours": 24,
              "networkGroupMap": { "0.0.0.0/0": "home", "[::]/0": "home" },
              "groups": [
                {
                  "name": "home",
                  "enableBlocking": true,
                  "allowListUrls": [ "file:///etc/dns/blocklists/allowlist.txt" ],
                  "blockListUrls": [
                    "file:///etc/dns/blocklists/blocklist.txt",
                    "file:///etc/hosts",
                    "file:///etc/dns/blocklists/../porter.db",
                    "file:///etc/dns/blocklists/..%2Fporter.db",
                    "file:///etc/dns/other/blocklist.txt"
                  ]
                }
              ]
            }
            """,
            TestContext.Current.CancellationToken
        );
        Directory.CreateDirectory(folder.PathOf(ListSource.LocalFolder));
        await File.WriteAllTextAsync(
            folder.PathOf(ListSource.LocalFolder + "/blocklist.txt"),
            "ads.example\nok.ads.example\n",
            TestContext.Current.CancellationToken
        );
        await File.WriteAllTextAsync(
            folder.PathOf(ListSource.LocalFolder + "/allowlist.txt"),
            "ok.ads.example\n",
            TestContext.Current.CancellationToken
        );

        await using BlockingManager manager = await OpenAsync(folder);
        await manager.RefreshAllAsync(TestContext.Current.CancellationToken);

        string[] lists =
        [
            .. manager.Lists()
                .Select(static l => l.Source.Local + " " + l.Source.Value + " " + l.Action + " " + l.LastError)
                .Order(StringComparer.Ordinal),
        ];
        Assert.Equal(["True allowlist.txt Allow ", "True blocklist.txt Block "], lists);
        Assert.True(manager.Decide("ads.example", System.Net.IPAddress.Loopback).Blocked);
        Assert.False(manager.Decide("ok.ads.example", System.Net.IPAddress.Loopback).Blocked);
    }

    private static async Task<BlockingManager> OpenAsync(ConfigFolder folder, string[]? firstStartListUrls = null)
    {
        DataStore data = await DataStore.OpenAsync(folder.Path, TestContext.Current.CancellationToken);
        LogManager log = new(false, folder.Path);
        return await BlockingManager.OpenAsync(
            data.Porter,
            folder.Path,
            firstStartListUrls ?? [],
            log,
            static () => new FakeWeb(new ConcurrentDictionary<string, string>()),
            static _ => null,
            TimeProvider.System,
            TestContext.Current.CancellationToken
        );
    }
}
