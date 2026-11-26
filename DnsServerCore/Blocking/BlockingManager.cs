#nullable enable

using System;
using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using DnsServerCore.Data;
using Microsoft.Data.Sqlite;

namespace DnsServerCore.Blocking;

/// <summary>Makes the handler a list download goes through, so the server's proxy applies and a test can stand in.
/// </summary>
internal delegate HttpMessageHandler BlockListHttpHandlerFactory();

/// <summary>The ID of the device a client address belongs to, or null when the device registry knows none.</summary>
internal delegate string? DeviceOfAddress(IPAddress address);

internal sealed record BlockingGroupView(
    long Id,
    string Name,
    IReadOnlyList<long> ListIds,
    int DeviceCount,
    bool BuiltIn
);

/// <param name="Format">Of the last good download; <see cref="BlockListFormat.Domains"/> before the first.</param>
/// <param name="HitsToday">
/// Names this list decided since the server's midnight (<see cref="ServerDay"/>), or since it started if later.
/// </param>
internal sealed record BlockingListView(
    long Id,
    string Name,
    ListSource Source,
    BlockingAction Action,
    BlockListFormat Format,
    bool Enabled,
    long EntryCount,
    long HitsToday,
    DateTime? LastUpdatedAt,
    string? LastError
);

/// <param name="HitsToday">Names this rule decided, counted as a list's are.</param>
internal sealed record BlockingRuleView(
    long Id,
    BlockingAction Action,
    BlockingRuleKind Kind,
    string Value,
    long? GroupId,
    string? DeviceId,
    long HitsToday,
    DateTime CreatedAt,
    string? Comment
);

/// <param name="Until">Null when blocking isn't paused, and when it is paused until someone resumes.</param>
internal sealed record BlockingPauseView(bool Paused, DateTime? Until, IReadOnlyList<BlockingDevicePause> Devices);

internal sealed record BlockingDevicePause(string DeviceId, DateTime Until);

/// <summary>A change blocking refused, with the request field at fault.</summary>
internal sealed class BlockingChangeException : Exception
{
    public BlockingChangeException(string field, string message, bool conflict = false)
        : base(message)
    {
        Field = field;
        Conflict = conflict;
    }

    public string Field { get; }

    /// <summary>True when the change clashes with what exists, false when the value itself is wrong.</summary>
    public bool Conflict { get; }
}

/// <summary>
/// Blocking's state and its home in porter.db: lists and their downloads, groups, rules, each device's group, and
/// pauses. Memory answers every query from a <see cref="BlockingSnapshot"/>; a change is written to porter.db first
/// and then builds a new snapshot.
/// </summary>
internal sealed class BlockingManager : IAsyncDisposable
{
    public const long EveryoneGroupId = 1;
    public const int MaxListBytes = 64 * 1024 * 1024;
    public const int MaxNameLength = 100;
    public const int MaxCommentLength = 255;
    public const int MaxUpdateIntervalHours = 168;

    private const int SqliteConstraint = 19;
    private static readonly TimeSpan DownloadTimeout = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan ScheduleInterval = TimeSpan.FromMinutes(15);

    private readonly Database _database;
    private readonly string _configFolder;
    private readonly LogManager _log;
    private readonly BlockListHttpHandlerFactory _createHandler;
    private readonly DeviceOfAddress _deviceOf;
    private volatile int _updateIntervalHours = 24;
    private readonly TimeProvider _time;

    // Held across each change: the write to porter.db, the change in memory, and the new snapshot.
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Lock _stateLock = new();
    private readonly CancellationTokenSource _stopping = new();

    private readonly Dictionary<long, Group> _groups = [];
    private readonly Dictionary<long, ListState> _lists = [];
    private readonly Dictionary<long, BlockingRuleRow> _rules = [];

    private readonly ConcurrentDictionary<long, long> _listHits = new();
    private readonly ConcurrentDictionary<long, long> _ruleHits = new();

    // Downloads started without a caller waiting, each here until it ends.
    private readonly ConcurrentDictionary<Task, byte> _background = new();
    private DateOnly _hitsDay;

    private volatile BlockingSnapshot _snapshot = BlockingSnapshot.Empty;
    private volatile FrozenDictionary<string, long> _deviceGroups = FrozenDictionary<string, long>.Empty;
    private volatile Pauses _pauses = Pauses.None;
    private Task? _loop;

    private BlockingManager(
        Database database,
        string configFolder,
        LogManager log,
        BlockListHttpHandlerFactory createHandler,
        DeviceOfAddress deviceOf,
        TimeProvider time
    )
    {
        _database = database;
        _configFolder = configFolder;
        _log = log;
        _createHandler = createHandler;
        _deviceOf = deviceOf;
        _time = time;
        _hitsDay = Today();
    }

    /// <summary>Raised after a list's download ends, with why it failed or null. For the web UI's notice.</summary>
    public event Action<BlockingListView, string?>? ListRefreshed;

    /// <summary>Raised after any pause starts or ends.</summary>
    public event Action<BlockingPauseView>? PauseChanged;

    /// <summary>Loads blocking from porter.db and reads each list's stored download.</summary>
    /// <param name="configFolder">
    /// Where upstream's blocking files are, read once when porter.db doesn't hold blocking yet, and whose
    /// <see cref="ListSource.LocalFolder"/> local lists are read from.
    /// </param>
    /// <param name="firstStartListUrls">
    /// Lists for Everyone from DNS_SERVER_BLOCK_LIST_URLS on a first start, added by the same one-time import.
    /// </param>
    /// <exception cref="InvalidDataException">
    /// One of upstream's files can't be read, and nothing was imported, or a stored list's source is damaged.
    /// </exception>
    public static async Task<BlockingManager> OpenAsync(
        Database database,
        string configFolder,
        IReadOnlyList<string> firstStartListUrls,
        LogManager log,
        BlockListHttpHandlerFactory createHandler,
        DeviceOfAddress deviceOf,
        TimeProvider time,
        CancellationToken cancellationToken
    )
    {
        BlockingManager manager = new(database, configFolder, log, createHandler, deviceOf, time);
        await manager.ImportAsync(firstStartListUrls, cancellationToken);
        await manager.LoadAsync(cancellationToken);
        return manager;
    }

    /// <summary>Starts the loop that downloads lists when they come due.</summary>
    public void Start()
    {
        lock (_stateLock)
            _loop ??= Task.Run(RunAsync);
    }

    public async ValueTask DisposeAsync()
    {
        await _stopping.CancelAsync();

        Task? loop;
        lock (_stateLock)
            loop = _loop;

        if (loop is not null)
            await loop;

        await IdleAsync();
        _stopping.Dispose();
        _gate.Dispose();
    }

    /// <summary>Waits for the downloads a new list or a new URL started on their own.</summary>
    internal Task IdleAsync() => Task.WhenAll(_background.Keys);

    /// <summary>
    /// Decides one name for the client that asked. Nothing matches while blocking is paused for the network or for
    /// the client's device. Called for every query that isn't answered from a zone.
    /// </summary>
    /// <param name="name">The name asked for, in lower case with no trailing dot.</param>
    /// <param name="countHit">False for a caller asking again about a query already counted.</param>
    public BlockingVerdict Decide(ReadOnlySpan<char> name, IPAddress client, bool countHit = true)
    {
        Pauses pauses = _pauses;
        DateTime now = pauses.Any ? _time.GetUtcNow().UtcDateTime : default;
        if (pauses.Network && ((pauses.NetworkUntil is null) || (pauses.NetworkUntil > now)))
            return BlockingVerdict.NoMatch;

        string? deviceId = _deviceOf(client);
        long groupId = EveryoneGroupId;
        if (deviceId is not null)
        {
            if (pauses.Devices.TryGetValue(deviceId, out DateTime until) && (until > now))
                return BlockingVerdict.NoMatch;

            if (_deviceGroups.TryGetValue(deviceId, out long group))
                groupId = group;
        }

        BlockingVerdict verdict = _snapshot.Decide(name, groupId, deviceId);
        if (!countHit)
            return verdict;

        if (verdict.RuleId is long ruleId)
            Count(_ruleHits, ruleId);
        else if (verdict.ListId is long listId)
            Count(_listHits, listId);

        return verdict;
    }

    /// <summary>
    /// The verdict for a name in one group, and for a device when given, ignoring any pause and counting no hit, with
    /// the lists that name it but the group doesn't use.
    /// </summary>
    public (BlockingVerdict Verdict, List<(BlockingList List, string Rule, bool Exception)> Matches) Check(
        string name,
        long groupId,
        string? deviceId
    )
    {
        BlockingSnapshot snapshot = _snapshot;
        return (snapshot.Decide(name, groupId, deviceId), snapshot.MatchingLists(name));
    }

    /// <summary>The group a device is in.</summary>
    public long GroupOf(string deviceId) =>
        _deviceGroups.TryGetValue(deviceId, out long groupId) ? groupId : EveryoneGroupId;

    /// <summary>When a device's own pause ends, or null when it has none running.</summary>
    public DateTime? PausedUntil(string deviceId) =>
        _pauses.Devices.TryGetValue(deviceId, out DateTime until) && (until > _time.GetUtcNow().UtcDateTime)
            ? until
            : null;

    public List<BlockingGroupView> Groups()
    {
        FrozenDictionary<string, long> members = _deviceGroups;
        lock (_stateLock)
        {
            return
            [
                .. _groups.Values
                    .OrderBy(static g => g.Id)
                    .Select(g => new BlockingGroupView(
                        g.Id,
                        g.Name,
                        [.. g.ListIds.Order()],
                        members.Values.Count(id => id == g.Id),
                        g.BuiltIn
                    )),
            ];
        }
    }

    public List<BlockingListView> Lists()
    {
        RollHitsDay();
        lock (_stateLock)
            return [.. _lists.Values.OrderBy(static l => l.Row.Id).Select(View)];
    }

    public List<BlockingRuleView> Rules()
    {
        RollHitsDay();
        lock (_stateLock)
            return [.. _rules.Values.OrderBy(static r => r.Id).Select(View)];
    }

    public BlockingPauseView Pause() => View(_pauses, _time.GetUtcNow().UtcDateTime);

    /// <summary>The hours a list's download is good for; 0 never downloads it again.</summary>
    public int UpdateIntervalHours => _updateIntervalHours;

    /// <param name="hours">From 0, for never, to <see cref="MaxUpdateIntervalHours"/>.</param>
    public Task SetUpdateIntervalAsync(int hours) =>
        ChangeAsync(
            async connection =>
            {
                ArgumentOutOfRangeException.ThrowIfNegative(hours);
                ArgumentOutOfRangeException.ThrowIfGreaterThan(hours, MaxUpdateIntervalHours);

                await BlockingCommands.UpdateBlockingOptionsAsync(connection, hours, CancellationToken.None)
                    .ExecuteAsync(CancellationToken.None);
                _updateIntervalHours = hours;
                return true;
            },
            static _ => true
        );

    /// <summary>Makes a group that uses the given lists.</summary>
    /// <exception cref="BlockingChangeException">The name is taken or empty, or a list doesn't exist.</exception>
    public Task<BlockingGroupView> CreateGroupAsync(string name, IReadOnlyCollection<long> listIds) =>
        ChangeAsync(
            async connection =>
            {
                name = GroupName(name, except: null);
                CheckLists(listIds);

                await using SqliteTransaction transaction = connection.BeginTransaction();
                long id = await BlockingCommands.InsertBlockingGroupAsync(connection, name, CancellationToken.None)
                    .SingleAsync(CancellationToken.None);
                await WriteGroupListsAsync(connection, id, listIds);
                await transaction.CommitAsync(CancellationToken.None);

                lock (_stateLock)
                    _groups[id] = new Group(id, name, false, [.. listIds]);

                return id;
            },
            id => Groups().Single(g => g.Id == id)
        );

    /// <summary>Renames a group, sets the lists it uses, or both. Null leaves a part as it is.</summary>
    /// <returns>Null when no group has the ID.</returns>
    public Task<BlockingGroupView?> UpdateGroupAsync(long id, string? name, IReadOnlyCollection<long>? listIds) =>
        ChangeAsync(
            async connection =>
            {
                Group? group;
                lock (_stateLock)
                    _groups.TryGetValue(id, out group);

                if (group is null)
                    return false;

                string newName = group.Name;
                if ((name is not null) && !string.Equals(name.Trim(), group.Name, StringComparison.Ordinal))
                {
                    if (group.BuiltIn)
                        throw new BlockingChangeException("name", "A built-in group can't be renamed.", conflict: true);

                    newName = GroupName(name, except: id);
                }

                if (listIds is not null)
                    CheckLists(listIds);

                await using SqliteTransaction transaction = connection.BeginTransaction();
                await BlockingCommands.UpdateBlockingGroupAsync(connection, id, newName, CancellationToken.None)
                    .ExecuteAsync(CancellationToken.None);
                if (listIds is not null)
                    await WriteGroupListsAsync(connection, id, listIds);
                await transaction.CommitAsync(CancellationToken.None);

                lock (_stateLock)
                {
                    HashSet<long> uses = listIds is null ? group.ListIds : [.. listIds];
                    _groups[id] = group with { Name = newName, ListIds = uses };
                }

                return true;
            },
            found => found ? Groups().Single(g => g.Id == id) : null
        );

    /// <summary>Deletes a group and its rules. Its devices are in Everyone after.</summary>
    /// <returns>False when no group has the ID.</returns>
    /// <exception cref="BlockingChangeException">The group is built in.</exception>
    public Task<bool> DeleteGroupAsync(long id) =>
        ChangeAsync(
            async connection =>
            {
                Group? group;
                lock (_stateLock)
                    _groups.TryGetValue(id, out group);

                if (group is null)
                    return false;

                if (group.BuiltIn)
                    throw new BlockingChangeException("id", "A built-in group can't be deleted.", conflict: true);

                await BlockingCommands.DeleteBlockingGroupAsync(connection, id, CancellationToken.None)
                    .ExecuteAsync(CancellationToken.None);

                lock (_stateLock)
                {
                    _groups.Remove(id);
                    foreach (long ruleId in _rules.Values.Where(r => r.GroupId == id).Select(static r => r.Id).ToList())
                        _rules.Remove(ruleId);
                }

                _deviceGroups = _deviceGroups
                    .Where(pair => pair.Value != id)
                    .ToFrozenDictionary(StringComparer.Ordinal);
                return true;
            },
            static found => found
        );

    /// <summary>Puts a device in a group. Everyone takes it out of any other.</summary>
    /// <exception cref="BlockingChangeException">The group or the device doesn't exist.</exception>
    public Task SetDeviceGroupAsync(string deviceId, long groupId) =>
        ChangeAsync(
            async connection =>
            {
                lock (_stateLock)
                {
                    if (!_groups.ContainsKey(groupId))
                        throw new BlockingChangeException("groupId", "No group has this ID.");
                }

                Dictionary<string, long> members = new(_deviceGroups, StringComparer.Ordinal);
                if (groupId == EveryoneGroupId)
                {
                    await BlockingCommands.DeleteBlockingDeviceGroupAsync(connection, deviceId, CancellationToken.None)
                        .ExecuteAsync(CancellationToken.None);
                    members.Remove(deviceId);
                }
                else
                {
                    CancellationToken none = CancellationToken.None;
                    await DeviceWriteAsync(
                        BlockingCommands.UpsertBlockingDeviceGroupAsync(connection, deviceId, groupId, none)
                    );
                    members[deviceId] = groupId;
                }

                _deviceGroups = members.ToFrozenDictionary(StringComparer.Ordinal);
                return true;
            },
            static _ => true
        );

    /// <summary>
    /// Adds a list in Everyone and starts its first download in the background.
    /// </summary>
    /// <param name="name">
    /// Null takes the name the list gives itself, or until it is read, its host or file name.
    /// </param>
    /// <exception cref="BlockingChangeException">A list already has this source.</exception>
    public async Task<BlockingListView> AddListAsync(ListSource source, string? name, BlockingAction action)
    {
        BlockingListView added = await ChangeAsync(
            async connection =>
            {
                CheckUnused(source, except: null);
                bool named = !string.IsNullOrWhiteSpace(name);
                string listName = (named ? CheckText("name", name, MaxNameLength) : null) ?? source.DefaultName;

                CancellationToken none = CancellationToken.None;
                await using SqliteTransaction transaction = connection.BeginTransaction();
                long id = await BlockingCommands
                    .InsertBlockingListAsync(connection, listName, source.Value, source.Local, (long)action, true, none)
                    .SingleAsync(none);
                await BlockingCommands.InsertBlockingGroupListAsync(connection, EveryoneGroupId, id, none)
                    .ExecuteAsync(none);
                await transaction.CommitAsync(none);

                BlockingListRow row = new(
                    id,
                    listName,
                    source.Value,
                    source.Local,
                    (long)action,
                    true,
                    0,
                    0,
                    null,
                    null
                );
                lock (_stateLock)
                {
                    _lists[id] = new ListState(row, null, NameFromList: !named);
                    Group everyone = _groups[EveryoneGroupId];
                    _groups[EveryoneGroupId] = everyone with { ListIds = [.. everyone.ListIds, id] };
                }

                return id;
            },
            id => Lists().Single(l => l.Id == id)
        );

        RefreshInBackground(added.Id);
        return added;
    }

    /// <summary>
    /// Renames a list, turns it on or off, or moves it to a new source, which drops its download and reads the new
    /// one. Null leaves a part as it is.
    /// </summary>
    /// <returns>Null when no list has the ID.</returns>
    /// <exception cref="BlockingChangeException">Another list has the new source, or the name is empty.</exception>
    public async Task<BlockingListView?> UpdateListAsync(long id, string? name, ListSource? source, bool? enabled)
    {
        bool moved = false;
        BlockingListView? updated = await ChangeAsync(
            async connection =>
            {
                ListState? list;
                lock (_stateLock)
                    _lists.TryGetValue(id, out list);

                if (list is null)
                    return false;

                BlockingListRow row = list.Row;
                if (name is not null)
                    row = row with { Name = CheckText("name", name, MaxNameLength) ?? throw Empty("name") };

                if (enabled is bool on)
                    row = row with { Enabled = on };

                if (source is not null)
                {
                    CheckUnused(source, except: id);
                    moved = (source.Value != row.Source) || (source.Local != row.Local);
                    row = row with { Source = source.Value, Local = source.Local };
                }

                await using SqliteTransaction transaction = connection.BeginTransaction();
                await BlockingCommands
                    .UpdateBlockingListAsync(
                        connection,
                        id,
                        row.Name,
                        row.Source,
                        row.Local,
                        row.Enabled,
                        CancellationToken.None
                    )
                    .ExecuteAsync(CancellationToken.None);

                ParsedBlockList? content = list.Content;
                if (moved)
                {
                    await BlockingCommands.ClearBlockingListDownloadAsync(connection, id, CancellationToken.None)
                        .ExecuteAsync(CancellationToken.None);
                    row = row with { Format = 0, EntryCount = 0, LastUpdatedAt = null, LastError = null };
                    content = null;
                }

                await transaction.CommitAsync(CancellationToken.None);

                lock (_stateLock)
                {
                    bool nameFromList = list.NameFromList && (name is null);
                    _lists[id] = list with { Row = row, Content = content, NameFromList = nameFromList };
                }

                return true;
            },
            found => found ? Lists().Single(l => l.Id == id) : null
        );

        if (moved)
            RefreshInBackground(id);

        return updated;
    }

    /// <summary>Deletes a list, its download, and every group's use of it.</summary>
    /// <returns>False when no list has the ID.</returns>
    public Task<bool> DeleteListAsync(long id) =>
        ChangeAsync(
            async connection =>
            {
                lock (_stateLock)
                {
                    if (!_lists.ContainsKey(id))
                        return false;
                }

                await BlockingCommands.DeleteBlockingListAsync(connection, id, CancellationToken.None)
                    .ExecuteAsync(CancellationToken.None);

                lock (_stateLock)
                {
                    _lists.Remove(id);
                    foreach (Group group in _groups.Values.Where(g => g.ListIds.Contains(id)).ToList())
                        _groups[group.Id] = group with { ListIds = [.. group.ListIds.Where(listId => listId != id)] };
                }

                _listHits.TryRemove(id, out _);
                return true;
            },
            static found => found
        );

    /// <summary>Whether a list has this ID.</summary>
    public bool HasList(long id)
    {
        lock (_stateLock)
            return _lists.ContainsKey(id);
    }

    /// <summary>
    /// Downloads one list now, or reads its file again, and parses it. A failure keeps the copy the list had.
    /// </summary>
    /// <returns>Why it failed, or null when it worked or the list is gone.</returns>
    public async Task<string?> RefreshListAsync(long id, CancellationToken cancellationToken)
    {
        ListState? list;
        lock (_stateLock)
            _lists.TryGetValue(id, out list);

        if (list is null)
            return null;

        ListSource source = ListSource.FromStored(list.Row.Source, list.Row.Local);
        byte[]? bytes = null;
        ParsedBlockList? parsed = null;
        string? error;
        try
        {
            (bytes, error) = await ReadSourceAsync(source, cancellationToken);
            if (bytes is not null)
            {
                parsed = Parse(bytes);
                if (parsed.EntryCount == 0)
                    error = "The list holds no domain or pattern this server can read.";
            }
        }
        catch (Exception ex)
            when (ex is HttpRequestException or IOException or InvalidDataException or UnauthorizedAccessException)
        {
            error = ex.Message;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            error = "The download took longer than " + DownloadTimeout.TotalMinutes + " minutes.";
        }

        BlockingListView? view = await ChangeAsync(
            async connection =>
            {
                ListState? current;
                lock (_stateLock)
                    _lists.TryGetValue(id, out current);

                // Gone, or moved to another source while this read ran.
                if ((current is null) || (current.Row.Source != source.Value) || (current.Row.Local != source.Local))
                    return false;

                BlockingListRow row = current.Row;
                if ((error is null) && (parsed is not null) && (bytes is not null))
                {
                    string name = current.NameFromList && (parsed.Title is string title)
                        ? CheckText("name", title, MaxNameLength) ?? row.Name
                        : row.Name;
                    DateTimeOffset now = _time.GetUtcNow();
                    await BlockingCommands.UpdateBlockingListDownloadAsync(
                        connection,
                        id,
                        name,
                        (long)parsed.Format,
                        parsed.EntryCount,
                        now,
                        Gzip(bytes),
                        CancellationToken.None
                    ).ExecuteAsync(CancellationToken.None);

                    row = row with
                    {
                        Name = name,
                        Format = (long)parsed.Format,
                        EntryCount = parsed.EntryCount,
                        LastUpdatedAt = now,
                        LastError = null,
                    };

                    lock (_stateLock)
                        _lists[id] = current with { Row = row, Content = parsed };
                }
                else
                {
                    await BlockingCommands.UpdateBlockingListErrorAsync(connection, id, error, CancellationToken.None)
                        .ExecuteAsync(CancellationToken.None);

                    lock (_stateLock)
                        _lists[id] = current with { Row = row with { LastError = error } };
                }

                return true;
            },
            found => found ? Lists().SingleOrDefault(l => l.Id == id) : null
        );

        if (view is not null)
        {
            if (error is not null)
                _log.Write("Blocking could not update the list '" + view.Name + "' from " + source.Value + ": " + error);

            ListRefreshed?.Invoke(view, error);
        }

        return error;
    }

    /// <summary>Downloads every list that is turned on, one after another.</summary>
    public async Task RefreshAllAsync(CancellationToken cancellationToken)
    {
        foreach (BlockingListView list in Lists().Where(static l => l.Enabled))
            await RefreshListAsync(list.Id, cancellationToken);
    }

    /// <summary>Adds a rule.</summary>
    /// <param name="value">
    /// For a domain, the name in any form a list line takes, with <c>*.</c> in front for subdomains only. For a
    /// pattern, a regular expression the engine can run.
    /// </param>
    /// <exception cref="BlockingChangeException">
    /// The value can't be read, the group or device doesn't exist, or the same rule exists at that scope.
    /// </exception>
    public Task<BlockingRuleView> AddRuleAsync(
        BlockingAction action,
        BlockingRuleKind kind,
        string value,
        long? groupId,
        string? deviceId,
        string? comment
    ) =>
        ChangeAsync(
            async connection =>
            {
                BlockingRuleRow row = RuleRow(0, action, kind, value, groupId, deviceId, comment, _time.GetUtcNow());

                await using SqliteTransaction transaction = connection.BeginTransaction();
                await RuleWriteAsync(
                    BlockingCommands.InsertBlockingRuleAsync(
                        connection,
                        row.Action,
                        row.Kind,
                        row.Value,
                        row.GroupId,
                        row.DeviceId,
                        row.Comment,
                        row.CreatedAt,
                        CancellationToken.None
                    )
                );
                long id = await BlockingCommands.SelectLastBlockingRuleIdAsync(connection, CancellationToken.None)
                    .SingleAsync(CancellationToken.None) ?? 0;
                await transaction.CommitAsync(CancellationToken.None);

                lock (_stateLock)
                    _rules[id] = row with { Id = id };

                return id;
            },
            id => Rules().Single(r => r.Id == id)
        );

    /// <summary>Replaces a rule's action, value, scope, and comment. Its kind stays.</summary>
    /// <returns>Null when no rule has the ID.</returns>
    public Task<BlockingRuleView?> UpdateRuleAsync(
        long id,
        BlockingAction action,
        string value,
        long? groupId,
        string? deviceId,
        string? comment
    ) =>
        ChangeAsync(
            async connection =>
            {
                BlockingRuleRow? existing;
                lock (_stateLock)
                    _rules.TryGetValue(id, out existing);

                if (existing is null)
                    return false;

                BlockingRuleRow row = RuleRow(
                    id,
                    action,
                    (BlockingRuleKind)existing.Kind,
                    value,
                    groupId,
                    deviceId,
                    comment,
                    existing.CreatedAt
                );

                await RuleWriteAsync(
                    BlockingCommands.UpdateBlockingRuleAsync(
                        connection,
                        id,
                        row.Action,
                        row.Value,
                        row.GroupId,
                        row.DeviceId,
                        row.Comment,
                        CancellationToken.None
                    )
                );

                lock (_stateLock)
                    _rules[id] = row;

                return true;
            },
            found => found ? Rules().Single(r => r.Id == id) : null
        );

    /// <returns>False when no rule has the ID.</returns>
    public Task<bool> DeleteRuleAsync(long id) =>
        ChangeAsync(
            async connection =>
            {
                lock (_stateLock)
                {
                    if (!_rules.ContainsKey(id))
                        return false;
                }

                await BlockingCommands.DeleteBlockingRuleAsync(connection, id, CancellationToken.None)
                    .ExecuteAsync(CancellationToken.None);

                lock (_stateLock)
                    _rules.Remove(id);

                _ruleHits.TryRemove(id, out _);
                return true;
            },
            static found => found
        );

    /// <summary>Pauses all blocking for the network.</summary>
    /// <param name="minutes">How long, or null until someone resumes.</param>
    public Task PauseAsync(int? minutes) =>
        ChangePauseAsync(
            async connection =>
            {
                DateTimeOffset? until = minutes is int m ? _time.GetUtcNow().AddMinutes(m) : null;
                await BlockingCommands.UpsertBlockingPauseAsync(connection, until, CancellationToken.None)
                    .ExecuteAsync(CancellationToken.None);
                return _pauses with { Network = true, NetworkUntil = until?.UtcDateTime };
            }
        );

    public Task ResumeAsync() =>
        ChangePauseAsync(
            async connection =>
            {
                await BlockingCommands.DeleteBlockingPauseAsync(connection, CancellationToken.None)
                    .ExecuteAsync(CancellationToken.None);
                return _pauses with { Network = false, NetworkUntil = null };
            }
        );

    /// <summary>Pauses all blocking for one device.</summary>
    /// <exception cref="BlockingChangeException">No device has the ID.</exception>
    public Task PauseDeviceAsync(string deviceId, int minutes) =>
        ChangePauseAsync(
            async connection =>
            {
                DateTimeOffset until = _time.GetUtcNow().AddMinutes(minutes);
                await DeviceWriteAsync(
                    BlockingCommands.UpsertBlockingDevicePauseAsync(connection, deviceId, until, CancellationToken.None)
                );

                Dictionary<string, DateTime> devices = new(_pauses.Devices, StringComparer.Ordinal)
                {
                    [deviceId] = until.UtcDateTime,
                };
                return _pauses with { Devices = devices.ToFrozenDictionary(StringComparer.Ordinal) };
            }
        );

    public Task ResumeDeviceAsync(string deviceId) =>
        ChangePauseAsync(
            async connection =>
            {
                await BlockingCommands.DeleteBlockingDevicePauseAsync(connection, deviceId, CancellationToken.None)
                    .ExecuteAsync(CancellationToken.None);

                return _pauses with
                {
                    Devices = _pauses.Devices
                        .Where(pair => pair.Key != deviceId)
                        .ToFrozenDictionary(StringComparer.Ordinal),
                };
            }
        );

    private static BlockingChangeException Empty(string field) => new(field, "This can't be empty.");

    /// <summary>The text trimmed, or null when that leaves nothing.</summary>
    /// <exception cref="BlockingChangeException">It is too long or holds a control character.</exception>
    private static string? CheckText(string field, string? text, int maxLength)
    {
        string trimmed = (text ?? "").Trim();
        if (trimmed.Length == 0)
            return null;

        if (trimmed.Length > maxLength)
            throw new BlockingChangeException(field, "This can hold at most " + maxLength + " characters.");

        if (trimmed.Any(char.IsControl))
            throw new BlockingChangeException(field, "This can't hold a control character.");

        return trimmed;
    }

    private static ParsedBlockList Parse(byte[] bytes)
    {
        using MemoryStream stream = new(bytes, writable: false);
        using StreamReader reader = new(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return ParsedBlockList.Parse(reader);
    }

    private static byte[] Gzip(byte[] bytes)
    {
        using MemoryStream compressed = new();
        using (GZipStream gzip = new(compressed, CompressionLevel.Fastest, leaveOpen: true))
            gzip.Write(bytes);

        return compressed.ToArray();
    }

    private static byte[] Gunzip(byte[] compressed)
    {
        using MemoryStream source = new(compressed, writable: false);
        using GZipStream gzip = new(source, CompressionMode.Decompress);
        using MemoryStream bytes = new();
        gzip.CopyTo(bytes);
        return bytes.ToArray();
    }

    private static BlockingPauseView View(Pauses pauses, DateTime now)
    {
        bool network = pauses.Network && ((pauses.NetworkUntil is null) || (pauses.NetworkUntil > now));
        return new BlockingPauseView(
            network,
            network ? pauses.NetworkUntil : null,
            [
                .. pauses.Devices
                    .Where(pair => pair.Value > now)
                    .OrderBy(static pair => pair.Key, StringComparer.Ordinal)
                    .Select(static pair => new BlockingDevicePause(pair.Key, pair.Value)),
            ]
        );
    }

    private static async Task WriteGroupListsAsync(SqliteConnection connection, long groupId, IEnumerable<long> listIds)
    {
        await BlockingCommands.DeleteBlockingGroupListsAsync(connection, groupId, CancellationToken.None)
            .ExecuteAsync(CancellationToken.None);

        foreach (long listId in listIds.Distinct())
        {
            await BlockingCommands.InsertBlockingGroupListAsync(connection, groupId, listId, CancellationToken.None)
                .ExecuteAsync(CancellationToken.None);
        }
    }

    /// <summary>Runs a write that names a device, turning a missing device into a refused change.</summary>
    private static async Task DeviceWriteAsync(IAsyncEnumerable<NoRows> command)
    {
        try
        {
            await command.ExecuteAsync(CancellationToken.None);
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode == SqliteConstraint)
        {
            throw new BlockingChangeException("deviceId", "No device has this ID.");
        }
    }

    private DateOnly Today() => ServerDay.Today(_time);

    private void Count(ConcurrentDictionary<long, long> hits, long id)
    {
        RollHitsDay();
        hits.AddOrUpdate(id, 1, static (_, count) => count + 1);
    }

    private void RollHitsDay()
    {
        DateOnly today = Today();
        if (today == _hitsDay)
            return;

        lock (_stateLock)
        {
            if (today == _hitsDay)
                return;

            _hitsDay = today;
            _listHits.Clear();
            _ruleHits.Clear();
        }
    }

    private BlockingListView View(ListState list) =>
        new(
            list.Row.Id,
            list.Row.Name,
            ListSource.FromStored(list.Row.Source, list.Row.Local),
            (BlockingAction)list.Row.Action,
            (BlockListFormat)list.Row.Format,
            list.Row.Enabled,
            list.Row.EntryCount,
            _listHits.GetValueOrDefault(list.Row.Id),
            list.Row.LastUpdatedAt?.UtcDateTime,
            list.Row.LastError
        );

    private BlockingRuleView View(BlockingRuleRow rule) =>
        new(
            rule.Id,
            (BlockingAction)rule.Action,
            (BlockingRuleKind)rule.Kind,
            rule.Value,
            rule.GroupId,
            rule.DeviceId,
            _ruleHits.GetValueOrDefault(rule.Id),
            rule.CreatedAt.UtcDateTime,
            rule.Comment
        );

    /// <summary>A group name, trimmed and checked against the others.</summary>
    private string GroupName(string name, long? except)
    {
        string trimmed = CheckText("name", name, MaxNameLength) ?? throw Empty("name");
        lock (_stateLock)
        {
            bool taken = _groups.Values.Any(
                g => (g.Id != except) && string.Equals(g.Name, trimmed, StringComparison.OrdinalIgnoreCase)
            );
            if (taken)
                throw new BlockingChangeException("name", "Another group has this name.", conflict: true);
        }

        return trimmed;
    }

    private void CheckLists(IEnumerable<long> listIds)
    {
        lock (_stateLock)
        {
            if (listIds.Any(id => !_lists.ContainsKey(id)))
                throw new BlockingChangeException("listIds", "No list has one of these IDs.");
        }
    }

    private void CheckUnused(ListSource source, long? except)
    {
        lock (_stateLock)
        {
            if (_lists.Values.Any(l => (l.Row.Id != except) && (l.Row.Source == source.Value)))
            {
                throw source.Local
                    ? new BlockingChangeException("file", "Another list reads this file.", conflict: true)
                    : new BlockingChangeException("url", "Another list has this address.", conflict: true);
            }
        }
    }

    /// <summary>A rule as porter.db keeps it, with its value read and its scope checked.</summary>
    private BlockingRuleRow RuleRow(
        long id,
        BlockingAction action,
        BlockingRuleKind kind,
        string value,
        long? groupId,
        string? deviceId,
        string? comment,
        DateTimeOffset createdAt
    )
    {
        string stored;
        if (kind == BlockingRuleKind.Pattern)
        {
            stored = (value ?? "").Trim();
            if ((stored.Length == 0) || (BlockingNames.TryCompile(stored) is null))
            {
                throw new BlockingChangeException(
                    "value",
                    "This isn't a regular expression the server can run. It can't use lookarounds or backreferences."
                );
            }
        }
        else
        {
            ListLine line = BlockingNames.ParseLine(value ?? "");
            if (line.Kind != ListLineKind.Name)
                throw new BlockingChangeException("value", "This isn't a domain name.");

            stored = line.Text;
        }

        if ((groupId is not null) && (deviceId is not null))
            throw new BlockingChangeException("scope", "A rule is for everyone, one group, or one device.");

        if (groupId is long group)
        {
            lock (_stateLock)
            {
                if (!_groups.ContainsKey(group))
                    throw new BlockingChangeException("scope", "No group has this ID.");
            }
        }

        return new BlockingRuleRow(
            id,
            (long)action,
            (long)kind,
            stored,
            groupId,
            deviceId,
            CheckText("comment", comment, MaxCommentLength),
            createdAt
        );
    }

    /// <summary>Runs a rule write, turning a clash or a missing device into a refused change.</summary>
    private static async Task RuleWriteAsync(IAsyncEnumerable<NoRows> command)
    {
        try
        {
            await command.ExecuteAsync(CancellationToken.None);
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode == SqliteConstraint)
        {
            // SQLite names the unique index for a clash, and says only "FOREIGN KEY" for a missing device.
            throw ex.Message.Contains("UNIQUE", StringComparison.Ordinal)
                ? new BlockingChangeException("value", "This rule already exists at that scope.", conflict: true)
                : new BlockingChangeException("scope", "No device has this ID.");
        }
    }

    /// <summary>
    /// Makes one change: runs <paramref name="change"/> with the gate held, which writes porter.db and then memory,
    /// publishes a new snapshot, and gives back <paramref name="result"/> of what the change returned.
    /// </summary>
    private async Task<TResult> ChangeAsync<T, TResult>(Func<SqliteConnection, Task<T>> change, Func<T, TResult> result)
    {
        await _gate.WaitAsync();
        try
        {
            T changed = await _database.RunAsync((c, _) => change(c), CancellationToken.None);

            Publish();
            return result(changed);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task ChangePauseAsync(Func<SqliteConnection, Task<Pauses>> change)
    {
        await _gate.WaitAsync();
        try
        {
            _pauses = await _database.RunAsync((c, _) => change(c), CancellationToken.None);
        }
        finally
        {
            _gate.Release();
        }

        PauseChanged?.Invoke(Pause());
    }

    /// <summary>Builds the snapshot queries are decided from, out of what memory holds now.</summary>
    private void Publish()
    {
        lock (_stateLock)
        {
            _snapshot = new BlockingSnapshot(
                _rules.Values.Select(static r => new BlockingRule(
                    r.Id,
                    (BlockingAction)r.Action,
                    (BlockingRuleKind)r.Kind,
                    r.Value,
                    r.GroupId,
                    r.DeviceId
                )),
                _lists.Values
                    .Where(static l => l.Row.Enabled && (l.Content is not null))
                    .Select(static l => new BlockingList(
                        l.Row.Id,
                        l.Row.Name,
                        (BlockingAction)l.Row.Action,
                        l.Content ?? throw new InvalidOperationException()
                    )),
                _groups.ToDictionary(static g => g.Key, static g => (IReadOnlyCollection<long>)g.Value.ListIds)
            );
        }
    }

    /// <summary>
    /// Imports upstream's blocking into porter.db in one transaction, the first time only: its lists, each into the
    /// groups that used it, its groups, and their rules, with any first-start lists added to Everyone. The lists
    /// download once the loop starts.
    /// </summary>
    private Task ImportAsync(IReadOnlyList<string> firstStartListUrls, CancellationToken cancellationToken) =>
        _database.RunAsync((c, ct) => ImportAsync(c, firstStartListUrls, ct), cancellationToken);

    private async Task ImportAsync(
        SqliteConnection connection,
        IReadOnlyList<string> firstStartListUrls,
        CancellationToken cancellationToken
    )
    {
        SqliteConnection c = connection;
        CancellationToken ct = cancellationToken;

        if ((await BlockingCommands.SelectBlockingImportAsync(c, ct).ToListAsync(ct)).Count > 0)
            return;

        ImportedBlocking imported = BlockingImport.Read(_configFolder);

        List<string> sources = [.. imported.Files];
        if (firstStartListUrls.Count > 0)
        {
            BlockingImport.AddFirstStartLists(imported, firstStartListUrls);
            sources.Add("DNS_SERVER_BLOCK_LIST_URLS");
        }

        await using SqliteTransaction transaction = connection.BeginTransaction();

        Dictionary<ListSource, long> listIds = [];
        foreach ((ListSource source, BlockingAction action) in imported.Lists)
        {
            listIds[source] = await BlockingCommands
                .InsertBlockingListAsync(c, source.DefaultName, source.Value, source.Local, (long)action, true, ct)
                .SingleAsync(ct);
        }

        Dictionary<string, long> groupIds = new(StringComparer.OrdinalIgnoreCase);
        HashSet<(long? Group, BlockingAction Action, BlockingRuleKind Kind, string Value)> seen = [];
        int rules = 0;
        foreach (ImportedGroup group in imported.Groups)
        {
            long groupId = EveryoneGroupId;
            if (group.Name is string name)
            {
                string groupName = CheckedImportName(name);
                if (!groupIds.TryGetValue(groupName, out groupId))
                {
                    groupId = await BlockingCommands.InsertBlockingGroupAsync(c, groupName, ct).SingleAsync(ct);
                    groupIds.Add(groupName, groupId);
                }
            }

            foreach (ListSource source in group.Lists)
                await BlockingCommands.InsertBlockingGroupListAsync(c, groupId, listIds[source], ct).ExecuteAsync(ct);

            // A rule of Everyone's is for everyone, with no group named.
            long? scope = group.Name is null ? null : groupId;
            foreach (ImportedRule rule in group.Rules)
            {
                if (!seen.Add((scope, rule.Action, rule.Kind, rule.Value)))
                    continue;

                await BlockingCommands.InsertBlockingRuleAsync(
                    c,
                    (long)rule.Action,
                    (long)rule.Kind,
                    rule.Value,
                    scope,
                    null,
                    "Imported",
                    _time.GetUtcNow(),
                    ct
                ).ExecuteAsync(ct);
                rules++;
            }
        }

        if (imported.UpdateIntervalHours is int hours)
        {
            int clamped = Math.Clamp(hours, 0, MaxUpdateIntervalHours);
            await BlockingCommands.UpdateBlockingOptionsAsync(c, clamped, ct).ExecuteAsync(ct);
        }

        await BlockingCommands.InsertBlockingImportAsync(c, _time.GetUtcNow(), ct).ExecuteAsync(ct);
        await transaction.CommitAsync(ct);

        if (sources.Count == 0)
        {
            _log.Write("Blocking found no upstream files to import. porter.db holds blocking from now on.");
            return;
        }

        _log.Write(
            "Blocking imported " + imported.Lists.Count + " lists, " + groupIds.Count + " groups, and " + rules
            + " rules into porter.db from: " + string.Join(", ", sources) + ". They are no longer read."
        );
        foreach (string note in imported.Notes)
            _log.Write("Blocking import: " + note);
    }

    /// <summary>An imported group's name, cut to what a group name may hold.</summary>
    private static string CheckedImportName(string name)
    {
        string cleaned = new string([.. name.Where(static ch => !char.IsControl(ch))]).Trim();
        if (cleaned.Length == 0)
            cleaned = "Imported group";

        return cleaned.Length > MaxNameLength ? cleaned[..MaxNameLength] : cleaned;
    }

    private Task LoadAsync(CancellationToken cancellationToken) =>
        _database.RunAsync(LoadAsync, cancellationToken);

    private async Task LoadAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        SqliteConnection c = connection;
        CancellationToken ct = cancellationToken;

        List<long> options = await BlockingCommands.SelectBlockingOptionsAsync(c, ct).ToListAsync(ct);
        if (options.Count > 0)
            _updateIntervalHours = (int)Math.Clamp(options[0], 0, MaxUpdateIntervalHours);

        List<BlockingGroupRow> groups = await BlockingCommands.SelectBlockingGroupsAsync(c, ct).ToListAsync(ct);
        Dictionary<long, List<BlockingGroupListRow>> groupLists =
            await RowGroups.ReadAsync(BlockingCommands.SelectBlockingGroupListsAsync(c, ct), static r => r.GroupId, ct);
        List<BlockingListRow> lists = await BlockingCommands.SelectBlockingListsAsync(c, ct).ToListAsync(ct);
        List<BlockingListContentRow> contents =
            await BlockingCommands.SelectBlockingListContentsAsync(c, ct).ToListAsync(ct);
        List<BlockingRuleRow> rules = await BlockingCommands.SelectBlockingRulesAsync(c, ct).ToListAsync(ct);
        List<BlockingDeviceGroupRow> members =
            await BlockingCommands.SelectBlockingDeviceGroupsAsync(c, ct).ToListAsync(ct);
        List<BlockingPauseRow> pause = await BlockingCommands.SelectBlockingPauseAsync(c, ct).ToListAsync(ct);
        List<BlockingDevicePauseRow> devicePauses =
            await BlockingCommands.SelectBlockingDevicePausesAsync(c, ct).ToListAsync(ct);

        Dictionary<long, ParsedBlockList> parsed = [];
        foreach (BlockingListContentRow content in contents)
        {
            if (content.Content is not byte[] gzipped)
                continue;

            try
            {
                parsed[content.Id] = Parse(Gunzip(gzipped));
            }
            catch (InvalidDataException ex)
            {
                // The list is downloaded again when it comes due, which replaces the bad copy.
                _log.Write("Blocking could not read the stored download of list " + content.Id + ".", ex);
            }
        }

        lock (_stateLock)
        {
            foreach (BlockingGroupRow group in groups)
            {
                HashSet<long> listIds = [.. RowGroups.Of(groupLists, group.Id).Select(static r => r.ListId)];
                _groups[group.Id] = new Group(group.Id, group.Name, group.BuiltIn, listIds);
            }

            foreach (BlockingListRow list in lists)
            {
                // Fails the start on a damaged source, rather than the first time something shows the list.
                _ = ListSource.FromStored(list.Source, list.Local);
                _lists[list.Id] = new ListState(list, parsed.GetValueOrDefault(list.Id), NameFromList: false);
            }

            foreach (BlockingRuleRow rule in rules)
                _rules[rule.Id] = rule;
        }

        StringComparer ordinal = StringComparer.Ordinal;
        _deviceGroups = members.ToFrozenDictionary(static m => m.DeviceId, static m => m.GroupId, ordinal);
        _pauses = new Pauses(
            pause.Count > 0,
            pause.Count > 0 ? pause[0].Until?.UtcDateTime : null,
            devicePauses.ToFrozenDictionary(static p => p.DeviceId, static p => p.Until.UtcDateTime, ordinal)
        );

        Publish();
    }

    private async Task RunAsync()
    {
        using PeriodicTimer timer = new(ScheduleInterval, _time);
        try
        {
            do
            {
                int hours = _updateIntervalHours;
                DateTime now = _time.GetUtcNow().UtcDateTime;

                // A list never downloaded is due at once, whatever the interval.
                foreach (BlockingListView list in Lists().Where(static l => l.Enabled))
                {
                    bool due = list.LastUpdatedAt is DateTime updated
                        ? (hours > 0) && (updated.AddHours(hours) <= now)
                        : list.LastError is null;

                    if (due)
                        await RefreshListAsync(list.Id, _stopping.Token);
                }
            }
            while (await timer.WaitForNextTickAsync(_stopping.Token));
        }
        catch (OperationCanceledException)
        {
            // Stopping.
        }
        catch (Exception ex)
        {
            _log.Write(ex);
        }
    }

    /// <summary>Starts a list's download without making the caller wait for it.</summary>
    private void RefreshInBackground(long id)
    {
        TaskCompletionSource started = new();
        Task? download = null;
        download = DownloadAsync();
        _background[download] = 0;
        started.SetResult();

        async Task DownloadAsync()
        {
            // Listed before it can finish, so it always finds itself to remove.
            await started.Task;
            try
            {
                await RefreshListAsync(id, _stopping.Token);
            }
            catch (OperationCanceledException)
            {
                // Stopping.
            }
            catch (Exception ex)
            {
                _log.Write(ex);
            }
            finally
            {
                if (download is not null)
                    _background.TryRemove(download, out _);
            }
        }
    }

    /// <returns>The download's bytes, or why there are none.</returns>
    private async Task<(byte[]? Bytes, string? Error)> FetchAsync(Uri url, CancellationToken cancellationToken)
    {
        using HttpClient client = new(_createHandler(), disposeHandler: true) { Timeout = DownloadTimeout };
        using HttpResponseMessage response =
            await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken);

        if (!response.IsSuccessStatusCode)
            return (null, "The server answered " + (int)response.StatusCode + " " + response.ReasonPhrase + ".");

        if (response.Content.Headers.ContentLength > MaxListBytes)
            return (null, TooLarge);

        await using Stream body = await response.Content.ReadAsStreamAsync(cancellationToken);
        return await ReadAllAsync(body, cancellationToken);
    }

    /// <returns>The list's bytes, or why there are none.</returns>
    private Task<(byte[]? Bytes, string? Error)> ReadSourceAsync(
        ListSource source,
        CancellationToken cancellationToken
    ) =>
        source.Local ? ReadFileAsync(source, cancellationToken) : FetchAsync(new Uri(source.Value), cancellationToken);

    /// <returns>The file's bytes, or why there are none.</returns>
    private async Task<(byte[]? Bytes, string? Error)> ReadFileAsync(
        ListSource source,
        CancellationToken cancellationToken
    )
    {
        string path = source.PathIn(_configFolder);
        if (!File.Exists(path))
            return (null, "There is no file '" + source.Value + "' in the " + ListSource.LocalFolder + " folder.");

        await using FileStream file = new(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            bufferSize: 0,
            FileOptions.Asynchronous | FileOptions.SequentialScan
        );
        return await ReadAllAsync(file, cancellationToken);
    }

    private static string TooLarge => "The list is larger than " + (MaxListBytes / (1024 * 1024)) + " MiB.";

    /// <returns>Everything the stream holds, or why it was refused.</returns>
    private static async Task<(byte[]? Bytes, string? Error)> ReadAllAsync(
        Stream body,
        CancellationToken cancellationToken
    )
    {
        using MemoryStream copy = new();
        byte[] buffer = new byte[81920];
        int read;
        while ((read = await body.ReadAsync(buffer, cancellationToken)) > 0)
        {
            if (copy.Length + read > MaxListBytes)
                return (null, TooLarge);

            await copy.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
        }

        return (copy.ToArray(), null);
    }

    private sealed record Group(long Id, string Name, bool BuiltIn, HashSet<long> ListIds);

    /// <param name="NameFromList">True until someone names the list, so its first download may.</param>
    private sealed record ListState(BlockingListRow Row, ParsedBlockList? Content, bool NameFromList);

    private sealed record Pauses(bool Network, DateTime? NetworkUntil, FrozenDictionary<string, DateTime> Devices)
    {
        public static readonly Pauses None = new(false, null, FrozenDictionary<string, DateTime>.Empty);

        public bool Any => Network || (Devices.Count > 0);
    }
}
