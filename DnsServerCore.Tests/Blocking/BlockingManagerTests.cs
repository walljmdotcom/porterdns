using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using DnsServerCore.Blocking;
using DnsServerCore.Data;
using DnsServerCore.Tests.Auth;
using DnsServerCore.Tests.Devices;
using Xunit;

namespace DnsServerCore.Tests.Blocking;

/// <summary>
/// Blocking's lists, groups, rules, device groups, and pauses: each change is in porter.db when its call returns,
/// decides the next query, and is still there after a restart.
/// </summary>
public sealed class BlockingManagerTests
{
    private const long Everyone = BlockingManager.EveryoneGroupId;
    private const string Ads = "https://lists.test/ads.txt";
    private const string Kids = "https://lists.test/kids.txt";

    private static readonly IPAddress Laptop = IPAddress.Parse("192.0.2.10");
    private static readonly IPAddress Tablet = IPAddress.Parse("192.0.2.11");
    private static readonly IPAddress Stranger = IPAddress.Parse("192.0.2.99");

    /// <summary>
    /// A new list joins Everyone, downloads, takes the name in its header, and blocks. A restart reads the stored
    /// download with no network.
    /// </summary>
    [Fact]
    public async Task AList_Downloads_Blocks_AndIsStillThereAfterARestart()
    {
        await using Rig rig = await Rig.OpenAsync();
        rig.Web[Ads] = "! Title: Test Ads\n||ads.example^\n0.0.0.0 tracker.example\n";

        BlockingListView added = await rig.Manager.AddListAsync(Url(Ads), null, BlockingAction.Block);
        Assert.Equal("lists.test", added.Name);
        Assert.Null(added.LastUpdatedAt);
        await rig.Manager.IdleAsync();

        Assert.Null(await rig.Manager.RefreshListAsync(added.Id, Rig.Token));

        BlockingListView list = Assert.Single(rig.Manager.Lists());
        Assert.Equal("Test Ads", list.Name);
        Assert.Equal(2, list.EntryCount);
        Assert.Equal(BlockListFormat.Adblock, list.Format);
        Assert.NotNull(list.LastUpdatedAt);
        Assert.Equal([added.Id], rig.Manager.Groups().Single().ListIds);

        Assert.True(rig.Manager.Decide("x.ads.example", Stranger).Blocked);
        Assert.Equal(added.Id, rig.Manager.Decide("tracker.example", Laptop).ListId);
        Assert.Equal(BlockingVerdict.NoMatch, rig.Manager.Decide("fine.example", Laptop));
        Assert.Equal(2, rig.Manager.Lists().Single().HitsToday);

        rig.Web.Clear();
        await rig.ReopenAsync();

        Assert.Equal("Test Ads", rig.Manager.Lists().Single().Name);
        Assert.True(rig.Manager.Decide("ads.example", Laptop).Blocked);
    }

    /// <summary>A download that fails keeps what the list had and says why. A new URL drops the old download.</summary>
    [Fact]
    public async Task AFailedDownload_KeepsTheOldOne_AndANewUrlDropsIt()
    {
        await using Rig rig = await Rig.OpenAsync();
        rig.Web[Ads] = "ads.example\n";
        BlockingListView list = await rig.Manager.AddListAsync(Url(Ads), "My ads", BlockingAction.Block);
        await rig.Manager.IdleAsync();

        rig.Web.Remove(Ads, out _);
        Assert.Equal("The server answered 404 Not Found.", await rig.Manager.RefreshListAsync(list.Id, Rig.Token));

        BlockingListView failed = rig.Manager.Lists().Single();
        Assert.Equal("The server answered 404 Not Found.", failed.LastError);
        Assert.Equal("My ads", failed.Name);
        Assert.Equal(1, failed.EntryCount);
        Assert.True(rig.Manager.Decide("ads.example", Laptop).Blocked);

        rig.Web[Ads] = "<html>not a list</html>\n";
        Assert.StartsWith("The list holds no domain", await rig.Manager.RefreshListAsync(list.Id, Rig.Token));
        Assert.True(rig.Manager.Decide("ads.example", Laptop).Blocked);

        rig.Web[Kids] = "games.example\n";
        BlockingListView? moved = await rig.Manager.UpdateListAsync(list.Id, null, Url(Kids), null);
        Assert.Equal(0, moved?.EntryCount);
        Assert.Null(moved?.LastError);
        Assert.False(rig.Manager.Decide("ads.example", Laptop).Blocked);

        await rig.Manager.IdleAsync();
        Assert.True(rig.Manager.Decide("games.example", Laptop).Blocked);

        // Turned off, the list decides nothing, and deleting it leaves Everyone with no list.
        await rig.Manager.UpdateListAsync(list.Id, null, null, false);
        Assert.False(rig.Manager.Decide("games.example", Laptop).Blocked);

        Assert.True(await rig.Manager.DeleteListAsync(list.Id));
        Assert.False(await rig.Manager.DeleteListAsync(list.Id));
        Assert.Empty(rig.Manager.Groups().Single().ListIds);
    }

    [Fact]
    public async Task AList_NeedsASource_ThatNoOtherListHas()
    {
        await using Rig rig = await Rig.OpenAsync();
        await rig.Manager.AddListAsync(Url(Ads), null, BlockingAction.Block);
        await rig.Manager.AddListAsync(File("mine.txt"), null, BlockingAction.Block);

        BlockingChangeException taken = await Assert.ThrowsAsync<BlockingChangeException>(
            () => rig.Manager.AddListAsync(Url(Ads), null, BlockingAction.Allow)
        );
        Assert.True(taken.Conflict);
        Assert.Equal("url", taken.Field);

        BlockingChangeException read = await Assert.ThrowsAsync<BlockingChangeException>(
            () => rig.Manager.AddListAsync(File("mine.txt"), null, BlockingAction.Allow)
        );
        Assert.True(read.Conflict);
        Assert.Equal("file", read.Field);
    }

    /// <summary>
    /// A local list reads its file in the config folder's blocklists folder again at each refresh, so an edit to the
    /// file applies at the next one. A file that isn't there fails the refresh and keeps what the list had.
    /// </summary>
    [Fact]
    public async Task ALocalList_ReadsItsFileAgain_AtEachRefresh()
    {
        await using Rig rig = await Rig.OpenAsync();
        string folder = System.IO.Path.Combine(rig.FolderPath, ListSource.LocalFolder);
        string path = System.IO.Path.Combine(folder, "mine.txt");
        System.IO.Directory.CreateDirectory(folder);
        await System.IO.File.WriteAllTextAsync(path, "ads.example\n", Rig.Token);

        BlockingListView list = await rig.Manager.AddListAsync(File("mine.txt"), null, BlockingAction.Block);
        Assert.Equal("mine.txt", list.Name);
        await rig.Manager.IdleAsync();
        Assert.True(rig.Manager.Decide("ads.example", Stranger).Blocked);

        await System.IO.File.WriteAllTextAsync(path, "tracker.example\n", Rig.Token);
        Assert.Null(await rig.Manager.RefreshListAsync(list.Id, Rig.Token));
        Assert.False(rig.Manager.Decide("ads.example", Stranger).Blocked);
        Assert.True(rig.Manager.Decide("tracker.example", Stranger).Blocked);

        System.IO.File.Delete(path);
        Assert.Equal(
            "There is no file 'mine.txt' in the blocklists folder.",
            await rig.Manager.RefreshListAsync(list.Id, Rig.Token)
        );
        Assert.True(rig.Manager.Decide("tracker.example", Stranger).Blocked);
    }

    private static ListSource Url(string url) =>
        ListSource.FromUrl(url) ?? throw new ArgumentException("Not an http or https address.", nameof(url));

    private static ListSource File(string name) =>
        ListSource.FromFileName(name) ?? throw new ArgumentException("Not a file name.", nameof(name));

    /// <summary>
    /// A device in a group gets that group's lists and rules. Deleting the group puts it back in Everyone and takes
    /// the group's rules with it.
    /// </summary>
    [Fact]
    public async Task ADevicesGroup_PicksItsListsAndRules_AndDeletingTheGroupReturnsItToEveryone()
    {
        await using Rig rig = await Rig.OpenAsync();
        rig.Web[Ads] = "ads.example\n";
        rig.Web[Kids] = "games.example\n";
        BlockingListView ads = await rig.Manager.AddListAsync(Url(Ads), null, BlockingAction.Block);
        BlockingListView kidsList = await rig.Manager.AddListAsync(Url(Kids), null, BlockingAction.Block);
        await rig.Manager.IdleAsync();
        await rig.Manager.RefreshAllAsync(Rig.Token);

        await rig.Manager.UpdateGroupAsync(Everyone, null, [ads.Id]);
        BlockingGroupView kids = await rig.Manager.CreateGroupAsync(" Kids ", [ads.Id, kidsList.Id]);
        Assert.Equal("Kids", kids.Name);

        await rig.Manager.SetDeviceGroupAsync("tablet", kids.Id);
        await rig.Manager.AddRuleAsync(
            BlockingAction.Block,
            BlockingRuleKind.Domain,
            "video.example",
            kids.Id,
            null,
            null
        );

        Assert.Equal(1, rig.Manager.Groups().Single(g => g.Id == kids.Id).DeviceCount);
        Assert.Equal(kids.Id, rig.Manager.GroupOf("tablet"));
        Assert.True(rig.Manager.Decide("games.example", Tablet).Blocked);
        Assert.True(rig.Manager.Decide("video.example", Tablet).Blocked);
        Assert.False(rig.Manager.Decide("games.example", Laptop).Blocked);
        Assert.False(rig.Manager.Decide("games.example", Stranger).Blocked);

        await rig.ReopenAsync();
        Assert.True(rig.Manager.Decide("games.example", Tablet).Blocked);

        BlockingChangeException sameName = await Assert.ThrowsAsync<BlockingChangeException>(
            () => rig.Manager.CreateGroupAsync("kids", [])
        );
        Assert.True(sameName.Conflict);
        await Assert.ThrowsAsync<BlockingChangeException>(() => rig.Manager.CreateGroupAsync("Other", [999]));
        await Assert.ThrowsAsync<BlockingChangeException>(() => rig.Manager.SetDeviceGroupAsync("nobody", kids.Id));
        await Assert.ThrowsAsync<BlockingChangeException>(() => rig.Manager.SetDeviceGroupAsync("tablet", 999));
        await Assert.ThrowsAsync<BlockingChangeException>(() => rig.Manager.DeleteGroupAsync(Everyone));
        await Assert.ThrowsAsync<BlockingChangeException>(() => rig.Manager.UpdateGroupAsync(Everyone, "All", null));

        Assert.True(await rig.Manager.DeleteGroupAsync(kids.Id));
        Assert.Equal(Everyone, rig.Manager.GroupOf("tablet"));
        Assert.False(rig.Manager.Decide("games.example", Tablet).Blocked);
        Assert.False(rig.Manager.Decide("video.example", Tablet).Blocked);
        Assert.Empty(rig.Manager.Rules());

        await rig.ReopenAsync();
        Assert.Single(rig.Manager.Groups());
        Assert.Empty(rig.Manager.Rules());
    }

    [Fact]
    public async Task ARule_IsReadIntoADomain_CantRepeatAtItsScope_AndCanChangeAndGo()
    {
        await using Rig rig = await Rig.OpenAsync();
        BlockingManager manager = rig.Manager;

        BlockingRuleView rule = await manager.AddRuleAsync(
            BlockingAction.Block,
            BlockingRuleKind.Domain,
            "||Ads.Example^",
            null,
            null,
            " noisy "
        );
        Assert.Equal("ads.example", rule.Value);
        Assert.Equal("noisy", rule.Comment);
        Assert.True(manager.Decide("a.ads.example", Laptop).Blocked);
        Assert.Equal(1, manager.Rules().Single().HitsToday);

        BlockingChangeException repeat = await Assert.ThrowsAsync<BlockingChangeException>(
            () => manager.AddRuleAsync(BlockingAction.Block, BlockingRuleKind.Domain, "ads.example", null, null, null)
        );
        Assert.True(repeat.Conflict);

        // The same name for one device, and as an allow for everyone, are different rules.
        await manager.AddRuleAsync(BlockingAction.Block, BlockingRuleKind.Domain, "ads.example", null, "laptop", null);
        BlockingRuleView allow =
            await manager.AddRuleAsync(BlockingAction.Allow, BlockingRuleKind.Domain, "ads.example", null, null, null);
        Assert.False(manager.Decide("ads.example", Tablet).Blocked);
        Assert.True(manager.Decide("ads.example", Laptop).Blocked);

        (BlockingRuleKind Kind, string Value, long? Group, string? Device)[] refused =
        [
            (BlockingRuleKind.Domain, "not a domain", null, null),
            (BlockingRuleKind.Domain, "@@||ads.example^", null, null),
            (BlockingRuleKind.Pattern, "(unclosed", null, null),
            (BlockingRuleKind.Pattern, @"(?<=a)b", null, null),
            (BlockingRuleKind.Domain, "x.example", 999, null),
            (BlockingRuleKind.Domain, "x.example", null, "nobody"),
            (BlockingRuleKind.Domain, "x.example", Everyone, "laptop"),
        ];
        foreach ((BlockingRuleKind kind, string value, long? group, string? device) in refused)
        {
            BlockingChangeException bad = await Assert.ThrowsAsync<BlockingChangeException>(
                () => manager.AddRuleAsync(BlockingAction.Block, kind, value, group, device, null)
            );
            Assert.False(bad.Conflict);
        }

        BlockingRuleView? changed =
            await manager.UpdateRuleAsync(allow.Id, BlockingAction.Allow, "*.cdn.example", null, null, null);
        Assert.Equal("*.cdn.example", changed?.Value);
        Assert.True(manager.Decide("ads.example", Tablet).Blocked);
        Assert.Null(await manager.UpdateRuleAsync(999, BlockingAction.Allow, "x.example", null, null, null));

        await rig.ReopenAsync();
        Assert.Equal(3, rig.Manager.Rules().Count);
        Assert.True(rig.Manager.Decide("ads.example", Tablet).Blocked);

        Assert.True(await rig.Manager.DeleteRuleAsync(rule.Id));
        Assert.False(await rig.Manager.DeleteRuleAsync(rule.Id));
        Assert.False(rig.Manager.Decide("ads.example", Tablet).Blocked);
    }

    /// <summary>
    /// A pause stops every decision for the network or for one device until it runs out or someone resumes, and a
    /// restart keeps it.
    /// </summary>
    [Fact]
    public async Task APause_CoversTheNetworkOrOneDevice_UntilItEndsOrIsResumed()
    {
        await using Rig rig = await Rig.OpenAsync();
        await rig.Manager.AddRuleAsync(BlockingAction.Block, BlockingRuleKind.Domain, "ads.example", null, null, null);
        List<BlockingPauseView> raised = [];
        rig.Manager.PauseChanged += raised.Add;

        await rig.Manager.PauseDeviceAsync("laptop", 30);
        Assert.False(rig.Manager.Decide("ads.example", Laptop).Blocked);
        Assert.True(rig.Manager.Decide("ads.example", Tablet).Blocked);
        Assert.Equal(rig.Time.UtcNow.AddMinutes(30), rig.Manager.PausedUntil("laptop"));
        Assert.Equal(["laptop"], rig.Manager.Pause().Devices.Select(static d => d.DeviceId));
        Assert.False(rig.Manager.Pause().Paused);

        await rig.ReopenAsync();
        Assert.False(rig.Manager.Decide("ads.example", Laptop).Blocked);

        rig.Time.Advance(TimeSpan.FromMinutes(31));
        Assert.True(rig.Manager.Decide("ads.example", Laptop).Blocked);
        Assert.Null(rig.Manager.PausedUntil("laptop"));
        Assert.Empty(rig.Manager.Pause().Devices);

        await rig.Manager.PauseAsync(10);
        Assert.False(rig.Manager.Decide("ads.example", Tablet).Blocked);
        Assert.True(rig.Manager.Pause().Paused);
        Assert.Equal(rig.Time.UtcNow.AddMinutes(10), rig.Manager.Pause().Until);
        rig.Time.Advance(TimeSpan.FromMinutes(11));
        Assert.True(rig.Manager.Decide("ads.example", Tablet).Blocked);
        Assert.False(rig.Manager.Pause().Paused);

        await rig.Manager.PauseAsync(null);
        rig.Time.Advance(TimeSpan.FromDays(30));
        Assert.False(rig.Manager.Decide("ads.example", Tablet).Blocked);
        Assert.True(rig.Manager.Pause().Paused);
        Assert.Null(rig.Manager.Pause().Until);

        await rig.Manager.ResumeAsync();
        Assert.True(rig.Manager.Decide("ads.example", Tablet).Blocked);

        await rig.Manager.PauseDeviceAsync("tablet", 5);
        await rig.Manager.ResumeDeviceAsync("tablet");
        Assert.True(rig.Manager.Decide("ads.example", Tablet).Blocked);
        await Assert.ThrowsAsync<BlockingChangeException>(() => rig.Manager.PauseDeviceAsync("nobody", 5));
    }

    public static TheoryData<string, int, bool> HitDays { get; } = new()
    {
        // A minute before and after the server's midnight.
        { "2026-01-15T04:59:00Z", 2, true },
        // UTC's midnight is evening on the server, the same day.
        { "2026-01-15T23:59:00Z", 2, false },
        // The 25-hour day the clocks go back: 24 hours after its midnight it is still that day.
        { "2026-11-01T04:01:00Z", 24 * 60, false },
        { "2026-11-01T04:01:00Z", 25 * 60, true },
        // The 23-hour day the clocks go forward ends 23 hours after its midnight.
        { "2026-03-08T05:01:00Z", 22 * 60, false },
        { "2026-03-08T05:01:00Z", 23 * 60, true },
    };

    /// <summary>
    /// A list's and a rule's hits today start again at the server's midnight, and only then, however long the day.
    /// </summary>
    [Theory]
    [MemberData(nameof(HitDays))]
    public async Task HitsToday_StartAgainAtTheServersMidnight(string startText, int minutesLater, bool newDay)
    {
        DateTime start = DateTime.Parse(startText, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal);
        await using Rig rig = await Rig.OpenAsync(new ManualTime(start, TestZones.Eastern));
        rig.Web[Ads] = "tracker.example\n";
        BlockingListView list = await rig.Manager.AddListAsync(Url(Ads), "Ads", BlockingAction.Block);
        await rig.Manager.IdleAsync();
        Assert.Null(await rig.Manager.RefreshListAsync(list.Id, Rig.Token));
        await rig.Manager.AddRuleAsync(BlockingAction.Block, BlockingRuleKind.Domain, "ads.example", null, null, null);

        Assert.True(rig.Manager.Decide("tracker.example", Laptop).Blocked);
        Assert.True(rig.Manager.Decide("ads.example", Laptop).Blocked);
        Assert.Equal(1, rig.Manager.Lists().Single(l => l.Id == list.Id).HitsToday);
        Assert.Equal(1, rig.Manager.Rules().Single().HitsToday);

        rig.Time.Advance(TimeSpan.FromMinutes(minutesLater));

        long expected = newDay ? 0 : 1;
        Assert.Equal(expected, rig.Manager.Lists().Single(l => l.Id == list.Id).HitsToday);
        Assert.Equal(expected, rig.Manager.Rules().Single().HitsToday);

        Assert.True(rig.Manager.Decide("tracker.example", Laptop).Blocked);
        Assert.Equal(expected + 1, rig.Manager.Lists().Single(l => l.Id == list.Id).HitsToday);
    }

    /// <summary>Blocking over porter.db in a throwaway folder, with two known devices and a web of list files.
    /// </summary>
    private sealed class Rig : IAsyncDisposable
    {
        private readonly ConfigFolder _folder = new();
        private readonly LogManager _log;
        private DataStore? _data;
        private BlockingManager? _manager;

        private Rig(ManualTime time)
        {
            _log = new LogManager(false, _folder.Path);
            Time = time;
        }

        public static CancellationToken Token => TestContext.Current.CancellationToken;

        /// <summary>What each URL serves. A URL not here answers 404.</summary>
        public ConcurrentDictionary<string, string> Web { get; } = new();

        public ManualTime Time { get; }

        public BlockingManager Manager => _manager ?? throw new InvalidOperationException("The rig isn't open.");

        public string FolderPath => _folder.Path;

        /// <param name="time">Blocking's clock; now, in the host's zone, when null.</param>
        public static async Task<Rig> OpenAsync(ManualTime? time = null)
        {
            Rig rig = new(time ?? new ManualTime(ManualTime.WholeMillisecondNow()));
            rig._data = await DataStore.OpenAsync(rig._folder.Path, Token);
            await AuthStore.ExecuteAsync(
                rig._folder.Path,
                """
                INSERT INTO devices (id, first_seen_at, last_seen_at) VALUES ('laptop', 0, 0), ('tablet', 0, 0)
                """
            );
            await rig.ReopenAsync();
            return rig;
        }

        /// <summary>Opens blocking on porter.db again, as a restart does.</summary>
        public async Task ReopenAsync()
        {
            if (_manager is not null)
                await _manager.DisposeAsync();

            DataStore data = _data ?? throw new InvalidOperationException("The rig isn't open.");
            _manager = await BlockingManager.OpenAsync(
                data.Porter,
                _folder.Path,
                [],
                _log,
                () => new FakeWeb(Web),
                address => address.Equals(Laptop) ? "laptop" : address.Equals(Tablet) ? "tablet" : null,
                Time,
                Token
            );
        }

        public async ValueTask DisposeAsync()
        {
            await Manager.DisposeAsync();
            _data?.Dispose();
            await _log.DisposeAsync();
            _folder.Dispose();
        }
    }
}
