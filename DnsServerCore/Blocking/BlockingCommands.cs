#nullable enable

using System;
using System.Collections.Generic;
using System.Threading;
using DnsServerCore.Data;
using JMW.Database.Sqlite.Abstractions;
using Microsoft.Data.Sqlite;

namespace DnsServerCore.Blocking;

internal sealed record BlockingGroupRow(long Id, string Name, bool BuiltIn);

internal sealed record BlockingGroupListRow(long GroupId, long ListId);

/// <param name="Action">A <see cref="BlockingAction"/>.</param>
/// <param name="Format">A <see cref="BlockListFormat"/>, of the last good download.</param>
/// <param name="Source">The address, or with <paramref name="Local"/> the file name: see <see cref="ListSource"/>.</param>
/// <param name="LastError">Why the latest download failed, or null.</param>
internal sealed record BlockingListRow(
    long Id,
    string Name,
    string Source,
    bool Local,
    long Action,
    bool Enabled,
    long Format,
    long EntryCount,
    DateTimeOffset? LastUpdatedAt,
    string? LastError
);

/// <param name="Content">The download, gzipped. The command that reads these rows leaves out lists with none.</param>
internal sealed record BlockingListContentRow(long Id, byte[]? Content);

/// <param name="Action">A <see cref="BlockingAction"/>.</param>
/// <param name="Kind">A <see cref="BlockingRuleKind"/>.</param>
internal sealed record BlockingRuleRow(
    long Id,
    long Action,
    long Kind,
    string Value,
    long? GroupId,
    string? DeviceId,
    string? Comment,
    DateTimeOffset CreatedAt
);

internal sealed record BlockingDeviceGroupRow(string DeviceId, long GroupId);

/// <param name="Until">Null for a pause that lasts until someone resumes.</param>
internal sealed record BlockingPauseRow(long Id, DateTimeOffset? Until);

internal sealed record BlockingDevicePauseRow(string DeviceId, DateTimeOffset Until);

[CommandDatabase(DatabaseName.Porter)]
internal static partial class BlockingCommands
{
    /// <summary>When upstream's blocking files were imported; no row before that.</summary>
    [DatabaseCommand("Sql/SelectBlockingImport.sql")]
    public static partial IAsyncEnumerable<DateTimeOffset> SelectBlockingImportAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken
    );

    /// <summary>Records the import. A later call changes nothing.</summary>
    [DatabaseCommand("Sql/InsertBlockingImport.sql")]
    public static partial IAsyncEnumerable<NoRows> InsertBlockingImportAsync(
        SqliteConnection connection,
        DateTimeOffset importedAt,
        CancellationToken cancellationToken
    );

    /// <summary>The hours a list's download is good for; 0 never downloads again.</summary>
    [DatabaseCommand("Sql/SelectBlockingOptions.sql")]
    public static partial IAsyncEnumerable<long> SelectBlockingOptionsAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/UpdateBlockingOptions.sql")]
    public static partial IAsyncEnumerable<NoRows> UpdateBlockingOptionsAsync(
        SqliteConnection connection,
        long updateIntervalHours,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/SelectBlockingGroups.sql")]
    public static partial IAsyncEnumerable<BlockingGroupRow> SelectBlockingGroupsAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken
    );

    /// <returns>The new group's id.</returns>
    [DatabaseCommand("Sql/InsertBlockingGroup.sql")]
    public static partial IAsyncEnumerable<long> InsertBlockingGroupAsync(
        SqliteConnection connection,
        string name,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/UpdateBlockingGroup.sql")]
    public static partial IAsyncEnumerable<NoRows> UpdateBlockingGroupAsync(
        SqliteConnection connection,
        long id,
        string name,
        CancellationToken cancellationToken
    );

    /// <summary>
    /// Deletes a group that isn't built in, with its rules and its use of lists. Its devices are in Everyone after.
    /// </summary>
    [DatabaseCommand("Sql/DeleteBlockingGroup.sql")]
    public static partial IAsyncEnumerable<NoRows> DeleteBlockingGroupAsync(
        SqliteConnection connection,
        long id,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/SelectBlockingGroupLists.sql")]
    public static partial IAsyncEnumerable<BlockingGroupListRow> SelectBlockingGroupListsAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/DeleteBlockingGroupLists.sql")]
    public static partial IAsyncEnumerable<NoRows> DeleteBlockingGroupListsAsync(
        SqliteConnection connection,
        long groupId,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/InsertBlockingGroupList.sql")]
    public static partial IAsyncEnumerable<NoRows> InsertBlockingGroupListAsync(
        SqliteConnection connection,
        long groupId,
        long listId,
        CancellationToken cancellationToken
    );

    /// <summary>Every list, without its download.</summary>
    [DatabaseCommand("Sql/SelectBlockingLists.sql")]
    public static partial IAsyncEnumerable<BlockingListRow> SelectBlockingListsAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken
    );

    /// <summary>The download of each list that has one.</summary>
    [DatabaseCommand("Sql/SelectBlockingListContents.sql")]
    public static partial IAsyncEnumerable<BlockingListContentRow> SelectBlockingListContentsAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken
    );

    /// <returns>The new list's id. It has no download yet.</returns>
    [DatabaseCommand("Sql/InsertBlockingList.sql")]
    public static partial IAsyncEnumerable<long> InsertBlockingListAsync(
        SqliteConnection connection,
        string name,
        string source,
        bool local,
        long action,
        bool enabled,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/UpdateBlockingList.sql")]
    public static partial IAsyncEnumerable<NoRows> UpdateBlockingListAsync(
        SqliteConnection connection,
        long id,
        string name,
        string source,
        bool local,
        bool enabled,
        CancellationToken cancellationToken
    );

    /// <summary>Stores a good download and clears the list's last error.</summary>
    [DatabaseCommand("Sql/UpdateBlockingListDownload.sql")]
    public static partial IAsyncEnumerable<NoRows> UpdateBlockingListDownloadAsync(
        SqliteConnection connection,
        long id,
        string name,
        long format,
        long entryCount,
        DateTimeOffset lastUpdatedAt,
        byte[] content,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/UpdateBlockingListError.sql")]
    public static partial IAsyncEnumerable<NoRows> UpdateBlockingListErrorAsync(
        SqliteConnection connection,
        long id,
        string? lastError,
        CancellationToken cancellationToken
    );

    /// <summary>Drops a list's download, as a change of its URL does.</summary>
    [DatabaseCommand("Sql/ClearBlockingListDownload.sql")]
    public static partial IAsyncEnumerable<NoRows> ClearBlockingListDownloadAsync(
        SqliteConnection connection,
        long id,
        CancellationToken cancellationToken
    );

    /// <summary>Deletes a list, its download, and every group's use of it.</summary>
    [DatabaseCommand("Sql/DeleteBlockingList.sql")]
    public static partial IAsyncEnumerable<NoRows> DeleteBlockingListAsync(
        SqliteConnection connection,
        long id,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/SelectBlockingRules.sql")]
    public static partial IAsyncEnumerable<BlockingRuleRow> SelectBlockingRulesAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken
    );

    /// <summary>
    /// Adds a rule. <see cref="SelectLastBlockingRuleIdAsync"/> on the same connection gives its id: the insert can't
    /// return it, because the command validator can't run a returning insert whose row points at other tables.
    /// </summary>
    /// <exception cref="SqliteException">The same rule exists at that scope, or its group or device doesn't.
    /// </exception>
    [DatabaseCommand("Sql/InsertBlockingRule.sql")]
    public static partial IAsyncEnumerable<NoRows> InsertBlockingRuleAsync(
        SqliteConnection connection,
        long action,
        long kind,
        string value,
        long? groupId,
        string? deviceId,
        string? comment,
        DateTimeOffset createdAt,
        CancellationToken cancellationToken
    );

    /// <summary>The id of the row this connection inserted last. Never null: the validator reads any expression so.
    /// </summary>
    [DatabaseCommand("Sql/SelectLastBlockingRuleId.sql")]
    public static partial IAsyncEnumerable<long?> SelectLastBlockingRuleIdAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/UpdateBlockingRule.sql")]
    public static partial IAsyncEnumerable<NoRows> UpdateBlockingRuleAsync(
        SqliteConnection connection,
        long id,
        long action,
        string value,
        long? groupId,
        string? deviceId,
        string? comment,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/DeleteBlockingRule.sql")]
    public static partial IAsyncEnumerable<NoRows> DeleteBlockingRuleAsync(
        SqliteConnection connection,
        long id,
        CancellationToken cancellationToken
    );

    /// <summary>The devices in a group other than Everyone.</summary>
    [DatabaseCommand("Sql/SelectBlockingDeviceGroups.sql")]
    public static partial IAsyncEnumerable<BlockingDeviceGroupRow> SelectBlockingDeviceGroupsAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/UpsertBlockingDeviceGroup.sql")]
    public static partial IAsyncEnumerable<NoRows> UpsertBlockingDeviceGroupAsync(
        SqliteConnection connection,
        string deviceId,
        long groupId,
        CancellationToken cancellationToken
    );

    /// <summary>Puts a device back in Everyone.</summary>
    [DatabaseCommand("Sql/DeleteBlockingDeviceGroup.sql")]
    public static partial IAsyncEnumerable<NoRows> DeleteBlockingDeviceGroupAsync(
        SqliteConnection connection,
        string deviceId,
        CancellationToken cancellationToken
    );

    /// <summary>The network's pause; no row when blocking isn't paused.</summary>
    [DatabaseCommand("Sql/SelectBlockingPause.sql")]
    public static partial IAsyncEnumerable<BlockingPauseRow> SelectBlockingPauseAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/UpsertBlockingPause.sql")]
    public static partial IAsyncEnumerable<NoRows> UpsertBlockingPauseAsync(
        SqliteConnection connection,
        DateTimeOffset? until,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/DeleteBlockingPause.sql")]
    public static partial IAsyncEnumerable<NoRows> DeleteBlockingPauseAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/SelectBlockingDevicePauses.sql")]
    public static partial IAsyncEnumerable<BlockingDevicePauseRow> SelectBlockingDevicePausesAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/UpsertBlockingDevicePause.sql")]
    public static partial IAsyncEnumerable<NoRows> UpsertBlockingDevicePauseAsync(
        SqliteConnection connection,
        string deviceId,
        DateTimeOffset until,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/DeleteBlockingDevicePause.sql")]
    public static partial IAsyncEnumerable<NoRows> DeleteBlockingDevicePauseAsync(
        SqliteConnection connection,
        string deviceId,
        CancellationToken cancellationToken
    );
}
