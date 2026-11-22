#nullable enable

using System;
using System.Collections.Generic;
using System.Net;
using System.Threading;
using DnsServerCore.Data;
using JMW.Database.Sqlite.Abstractions;
using Microsoft.Data.Sqlite;

namespace DnsServerCore.Auth;

internal sealed record AuthSettingsRow(
    long IdleTimeoutSeconds,
    bool SsoEnabled,
    string? SsoAuthority,
    string? SsoClientId,
    string? SsoClientSecret,
    string? SsoMetadataAddress,
    bool SsoAllowSignup,
    bool SsoAllowSignupOnlyForMappedUsers
);

internal sealed record SsoScopeRow(string Scope);

internal sealed record SsoGroupMapRow(string RemoteGroup, string LocalGroup);

internal sealed record GroupRow(string Name, string Description);

/// <param name="Type">A <see cref="UserType"/>.</param>
/// <param name="PasswordHashType">A <see cref="UserPasswordHashType"/>.</param>
internal sealed record UserRow(
    string Username,
    string DisplayName,
    long Type,
    string? SsoIdentifier,
    long PasswordHashType,
    long PasswordIterations,
    byte[]? PasswordSalt,
    string? PasswordHash,
    string? TotpKeyUri,
    bool TotpEnabled,
    bool Disabled,
    long SessionTimeoutSeconds,
    DateTimeOffset PreviousSignInAt,
    IPAddress PreviousSignInAddress,
    DateTimeOffset RecentSignInAt,
    IPAddress RecentSignInAddress
);

internal sealed record GroupMemberRow(string Username, string GroupName);

internal sealed record SectionRow(long Section);

internal sealed record SectionUserGrantRow(long Section, string Username, long Flags);

internal sealed record SectionGroupGrantRow(long Section, string GroupName, long Flags);

internal sealed record SectionItemRow(long Section, string Item);

internal sealed record ItemUserGrantRow(long Section, string Item, string Username, long Flags);

internal sealed record ItemGroupGrantRow(long Section, string Item, string GroupName, long Flags);

/// <param name="Type">A <see cref="UserSessionType"/>.</param>
/// <param name="SignInMethod">A <see cref="ConsoleSignInMethod"/>.</param>
internal sealed record SessionRow(
    string Token,
    long Type,
    string? Name,
    string Username,
    DateTimeOffset LastSeenAt,
    IPAddress LastSeenAddress,
    string? LastSeenUserAgent,
    DateTimeOffset? CreatedAt,
    long SignInMethod,
    DateTimeOffset? ExpiresAt
);

internal sealed record TokenPermissionRow(string Token, long Section, long Flags);

[CommandDatabase(DatabaseName.Porter)]
internal static partial class AuthCommands
{
    /// <summary>The one row of settings, or none when porter.db holds no auth data.</summary>
    [DatabaseCommand("Sql/SelectAuthSettings.sql")]
    public static partial IAsyncEnumerable<AuthSettingsRow> SelectAuthSettingsAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/SelectSsoScopes.sql")]
    public static partial IAsyncEnumerable<SsoScopeRow> SelectSsoScopesAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/SelectSsoGroupMap.sql")]
    public static partial IAsyncEnumerable<SsoGroupMapRow> SelectSsoGroupMapAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/SelectGroups.sql")]
    public static partial IAsyncEnumerable<GroupRow> SelectGroupsAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/SelectUsers.sql")]
    public static partial IAsyncEnumerable<UserRow> SelectUsersAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/SelectGroupMembers.sql")]
    public static partial IAsyncEnumerable<GroupMemberRow> SelectGroupMembersAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/SelectSections.sql")]
    public static partial IAsyncEnumerable<SectionRow> SelectSectionsAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/SelectSectionUserGrants.sql")]
    public static partial IAsyncEnumerable<SectionUserGrantRow> SelectSectionUserGrantsAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/SelectSectionGroupGrants.sql")]
    public static partial IAsyncEnumerable<SectionGroupGrantRow> SelectSectionGroupGrantsAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/SelectSectionItems.sql")]
    public static partial IAsyncEnumerable<SectionItemRow> SelectSectionItemsAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/SelectItemUserGrants.sql")]
    public static partial IAsyncEnumerable<ItemUserGrantRow> SelectItemUserGrantsAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/SelectItemGroupGrants.sql")]
    public static partial IAsyncEnumerable<ItemGroupGrantRow> SelectItemGroupGrantsAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/SelectSessions.sql")]
    public static partial IAsyncEnumerable<SessionRow> SelectSessionsAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/SelectTokenPermissions.sql")]
    public static partial IAsyncEnumerable<TokenPermissionRow> SelectTokenPermissionsAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken
    );

    /// <summary>Deletes every user and, through the foreign keys, their memberships, grants, and sessions.</summary>
    [DatabaseCommand("Sql/DeleteUsers.sql")]
    public static partial IAsyncEnumerable<NoRows> DeleteUsersAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken
    );

    /// <summary>Deletes every group and, through the foreign keys, its memberships and grants.</summary>
    [DatabaseCommand("Sql/DeleteGroups.sql")]
    public static partial IAsyncEnumerable<NoRows> DeleteGroupsAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken
    );

    /// <summary>Deletes every section and, through the foreign keys, its items and their grants.</summary>
    [DatabaseCommand("Sql/DeleteSections.sql")]
    public static partial IAsyncEnumerable<NoRows> DeleteSectionsAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/DeleteSsoScopes.sql")]
    public static partial IAsyncEnumerable<NoRows> DeleteSsoScopesAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/DeleteSsoGroupMap.sql")]
    public static partial IAsyncEnumerable<NoRows> DeleteSsoGroupMapAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/UpsertAuthSettings.sql")]
    public static partial IAsyncEnumerable<NoRows> UpsertAuthSettingsAsync(
        SqliteConnection connection,
        long idleTimeoutSeconds,
        bool ssoEnabled,
        string? ssoAuthority,
        string? ssoClientId,
        string? ssoClientSecret,
        string? ssoMetadataAddress,
        bool ssoAllowSignup,
        bool ssoAllowSignupOnlyForMappedUsers,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/InsertSsoScopes.sql")]
    public static partial IAsyncEnumerable<NoRows> InsertSsoScopesAsync(
        SqliteConnection connection,
        List<string> scopes,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/InsertSsoGroupMapEntry.sql")]
    public static partial IAsyncEnumerable<NoRows> InsertSsoGroupMapEntryAsync(
        SqliteConnection connection,
        string remoteGroup,
        string localGroup,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/InsertGroup.sql")]
    public static partial IAsyncEnumerable<NoRows> InsertGroupAsync(
        SqliteConnection connection,
        string name,
        string description,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/InsertUser.sql")]
    public static partial IAsyncEnumerable<NoRows> InsertUserAsync(
        SqliteConnection connection,
        string username,
        string displayName,
        long type,
        string? ssoIdentifier,
        long passwordHashType,
        long passwordIterations,
        byte[]? passwordSalt,
        string? passwordHash,
        string? totpKeyUri,
        bool totpEnabled,
        bool disabled,
        long sessionTimeoutSeconds,
        DateTimeOffset previousSignInAt,
        IPAddress previousSignInAddress,
        DateTimeOffset recentSignInAt,
        IPAddress recentSignInAddress,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/InsertGroupMembers.sql")]
    public static partial IAsyncEnumerable<NoRows> InsertGroupMembersAsync(
        SqliteConnection connection,
        string username,
        List<string> groupNames,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/InsertSection.sql")]
    public static partial IAsyncEnumerable<NoRows> InsertSectionAsync(
        SqliteConnection connection,
        long section,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/InsertSectionUserGrant.sql")]
    public static partial IAsyncEnumerable<NoRows> InsertSectionUserGrantAsync(
        SqliteConnection connection,
        long section,
        string username,
        long flags,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/InsertSectionGroupGrant.sql")]
    public static partial IAsyncEnumerable<NoRows> InsertSectionGroupGrantAsync(
        SqliteConnection connection,
        long section,
        string groupName,
        long flags,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/InsertSectionItem.sql")]
    public static partial IAsyncEnumerable<NoRows> InsertSectionItemAsync(
        SqliteConnection connection,
        long section,
        string item,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/InsertItemUserGrant.sql")]
    public static partial IAsyncEnumerable<NoRows> InsertItemUserGrantAsync(
        SqliteConnection connection,
        long section,
        string item,
        string username,
        long flags,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/InsertItemGroupGrant.sql")]
    public static partial IAsyncEnumerable<NoRows> InsertItemGroupGrantAsync(
        SqliteConnection connection,
        long section,
        string item,
        string groupName,
        long flags,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/InsertSession.sql")]
    public static partial IAsyncEnumerable<NoRows> InsertSessionAsync(
        SqliteConnection connection,
        string token,
        long type,
        string? name,
        string username,
        DateTimeOffset lastSeenAt,
        IPAddress lastSeenAddress,
        string? lastSeenUserAgent,
        DateTimeOffset? createdAt,
        long signInMethod,
        DateTimeOffset? expiresAt,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/InsertTokenPermission.sql")]
    public static partial IAsyncEnumerable<NoRows> InsertTokenPermissionAsync(
        SqliteConnection connection,
        string token,
        long section,
        long flags,
        CancellationToken cancellationToken
    );
}
