#nullable enable

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DnsServerCore.Data;
using JMW.Database.Sqlite.Abstractions;
using Microsoft.Data.Sqlite;

namespace DnsServerCore.Auth;

/// <summary>
/// How users, groups, grants, sessions, and the sign-in settings reach porter.db. Memory serves every read; each save
/// writes all of it again in one transaction.
/// </summary>
sealed partial class AuthManager
{
    const string AuthConfigFileName = "auth.config";
    const string ResetAdminFileName = "resetadmin.config";
    const int SaveSoonMilliseconds = 5000;

    readonly SemaphoreSlim _saveGate = new(1, 1);
    readonly Lock _pendingLock = new();
    readonly Timer _saveTimer;
    SqliteDataSource? _database;
    bool _savePending;
    bool _lastSeenPending;
    bool _disposed;

    /// <summary>
    /// Loads everything from porter.db. When porter.db holds no auth data yet, imports upstream's auth.config, with
    /// the signin.config earlier PorterDNS builds wrote, from the config folder in one transaction, or makes the
    /// default admin when there is no auth.config. The files are left where they are and never read again. A
    /// resetadmin.config in the config folder gives the admin user the password "admin" and is then deleted.
    /// </summary>
    /// <exception cref="InvalidDataException">
    /// porter.db holds only part of the auth data, or no users, or an upstream file can't be read. The caller fails
    /// the start rather than run with no one able to sign in.
    /// </exception>
    public async Task OpenAsync(SqliteDataSource database, CancellationToken cancellationToken)
    {
        await _saveGate.WaitAsync(cancellationToken);
        try
        {
            await using SqliteConnection connection = await database.OpenConnectionAsync(cancellationToken);
            StoredAuth stored = await StoredAuth.ReadAsync(connection, cancellationToken);

            string resetAdminFile = Path.Combine(_configFolder, ResetAdminFileName);
            bool resetAdmin = File.Exists(resetAdminFile);

            if (stored.Settings is AuthSettingsRow settings)
                Load(stored, settings);
            else if (stored.IsEmpty)
                ImportOrCreateDefault(resetAdmin ? resetAdminFile : null);
            else
                throw Damaged("it holds users, groups, grants, or sessions but no sign-in settings");

            _staticSessions = null;
            LoadStaticSessions();

            if (resetAdmin)
                ResetAdmin();

            if (resetAdmin || (stored.Settings is null))
                await WriteAsync(connection, cancellationToken);

            _database = database;

            if (resetAdmin)
                File.Delete(resetAdminFile);
        }
        finally
        {
            _saveGate.Release();
        }
    }

    /// <summary>
    /// Writes everything to porter.db now. A change that grants or removes access is saved this way before its
    /// request returns.
    /// </summary>
    /// <remarks>
    /// Takes no cancellation token: the change is already in memory, so a save cut short would leave porter.db
    /// behind what the server enforces.
    /// </remarks>
    /// <exception cref="SqliteException">The write failed. It is retried within seconds.</exception>
    public async Task SaveAsync()
    {
        await _saveGate.WaitAsync();
        try
        {
            await WriteNowAsync();
        }
        finally
        {
            _saveGate.Release();
        }
    }

    /// <summary>
    /// Writes everything to porter.db within a few seconds, for code that can't wait on a request: DHCP's zones,
    /// startup's zone grants, and dropping a session found expired.
    /// </summary>
    public void SaveSoon()
    {
        lock (_pendingLock)
        {
            if (_savePending || _disposed)
                return;

            _savePending = true;
            _saveTimer.Change(SaveSoonMilliseconds, Timeout.Infinite);
        }
    }

    /// <summary>
    /// Marks a session's last-seen time, or a user's last sign-in, as changed. It's written with the next save, or
    /// when the server stops.
    /// </summary>
    public void SaveLastSeenLater()
    {
        lock (_pendingLock)
        {
            _lastSeenPending = true;
        }
    }

    /// <summary>Writes what <see cref="SaveSoon"/> and <see cref="SaveLastSeenLater"/> left. Logs a failure.</summary>
    public async Task FlushAsync()
    {
        lock (_pendingLock)
        {
            if (!_savePending && !_lastSeenPending)
                return;
        }

        try
        {
            await SaveAsync();
        }
        catch (Exception ex)
        {
            _log.Write(ex);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
            return;

        lock (_pendingLock)
        {
            _disposed = true;
        }

        await _saveTimer.DisposeAsync();

        if (_database is not null)
            await FlushAsync();

        _saveGate.Dispose();
    }

    /// <summary>
    /// Replaces everything with a backup's auth.config and writes it to porter.db. When
    /// <paramref name="implantSession"/> is set, its user and the session itself are kept, so the caller stays signed
    /// in.
    /// </summary>
    /// <returns>Whether the SSO settings changed, so the web service restarts to apply them.</returns>
    public async Task<bool> RestoreAsync(Stream authConfig, UserSession? implantSession)
    {
        await _saveGate.WaitAsync();
        try
        {
            ReadConfigFrom(authConfig, out bool restartWebService);

            if (implantSession is not null)
                ImplantSession(implantSession);

            await WriteNowAsync();
            return restartWebService;
        }
        finally
        {
            _saveGate.Release();
        }
    }

    /// <summary>Replaces the sign-in settings with a backup's signin.config and writes them to porter.db.</summary>
    public async Task RestoreSignInAsync(Stream signInConfig)
    {
        await _saveGate.WaitAsync();
        try
        {
            ReadSignInConfigFrom(signInConfig);
            await WriteNowAsync();
        }
        finally
        {
            _saveGate.Release();
        }
    }

    /// <summary>Writes users, groups, grants, sessions, and SSO settings as auth.config, for a backup.</summary>
    public void WriteAuthBackupTo(Stream authConfig) => WriteConfigTo(authConfig);

    /// <summary>Writes the sign-in settings in signin.config's format, for a backup.</summary>
    public void WriteSignInBackupTo(Stream signInConfig) => WriteSignInConfigTo(signInConfig);

    private void ImportOrCreateDefault(string? resetAdminFile)
    {
        _groups = new ConcurrentDictionary<string, Group>(1, 4);
        _users = new ConcurrentDictionary<string, User>(1, 4);
        _permissions = new ConcurrentDictionary<PermissionSection, Permission>(1, 11);
        _sessions = new ConcurrentDictionary<string, UserSession>(1, 10);

        string authConfigFile = Path.Combine(_configFolder, AuthConfigFileName);

        // As upstream does, a resetadmin.config stands in for a missing auth.config.
        string? source = File.Exists(authConfigFile) ? authConfigFile : resetAdminFile;

        if (source is null)
        {
            CreateDefaultConfig();
            ApplySsoEnvironment();
            _log.Write("DNS Server made the default admin user in porter.db.");
            return;
        }

        string signInConfigFile = Path.Combine(_configFolder, SignInConfigFileName);
        string reading = signInConfigFile;

        try
        {
            // Reading sessions needs the idle timeout, so the sign-in settings load first.
            if (File.Exists(signInConfigFile))
            {
                using FileStream signIn = new(signInConfigFile, FileMode.Open, FileAccess.Read);
                ReadSignInConfigFrom(signIn);
            }

            reading = source;

            using FileStream auth = new(source, FileMode.Open, FileAccess.Read);
            ReadConfigFrom(auth, out _);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException or UriFormatException)
        {
            throw new InvalidDataException(
                "DNS Server could not import '" + reading + "' into porter.db, so nothing was imported: " + ex.Message,
                ex
            );
        }

        _log.Write("DNS Server imported '" + source + "' into porter.db. It is no longer read.");
    }

    /// <summary>Replaces what's in memory with what porter.db holds.</summary>
    private void Load(StoredAuth stored, AuthSettingsRow settings)
    {
        if (stored.Users.Count == 0)
            throw Damaged("it holds sign-in settings but no users");

        if (!stored.Groups.Any(static row => row.Name.Equals(Group.ADMINISTRATORS, StringComparison.OrdinalIgnoreCase)))
            throw Damaged("it holds no Administrators group");

        if (settings.IdleTimeoutSeconds is < MinIdleTimeoutSeconds or > MaxIdleTimeoutSeconds)
            throw Damaged("its idle timeout of " + settings.IdleTimeoutSeconds + " seconds is out of range");

        _idleTimeoutSeconds = (int)settings.IdleTimeoutSeconds;

        ConcurrentDictionary<string, Group> groups = new(1, 4);
        foreach (GroupRow row in stored.Groups)
            groups.TryAdd(row.Name.ToLowerInvariant(), new Group(row.Name, row.Description));

        ILookup<string, string> memberships =
            stored.Members.ToLookup(static row => row.Username, static row => row.GroupName);
        ConcurrentDictionary<string, User> users = new(1, 4);
        foreach (UserRow row in stored.Users)
        {
            IEnumerable<Group> memberOf = memberships[row.Username].Select(name => groups[name.ToLowerInvariant()]);
            users.TryAdd(row.Username, new User(row, memberOf));
        }

        ConcurrentDictionary<PermissionSection, Permission> permissions = new(1, 11);
        foreach (SectionRow row in stored.Sections)
            permissions.TryAdd((PermissionSection)row.Section, new Permission((PermissionSection)row.Section));

        foreach (SectionUserGrantRow row in stored.SectionUserGrants)
            permissions[(PermissionSection)row.Section].SetPermission(users[row.Username], (PermissionFlag)row.Flags);

        foreach (SectionGroupGrantRow row in stored.SectionGroupGrants)
        {
            permissions[(PermissionSection)row.Section]
                .SetPermission(groups[row.GroupName.ToLowerInvariant()], (PermissionFlag)row.Flags);
        }

        foreach (SectionItemRow row in stored.Items)
            permissions[(PermissionSection)row.Section].AddSubItem(row.Item);

        foreach (ItemUserGrantRow row in stored.ItemUserGrants)
        {
            permissions[(PermissionSection)row.Section]
                .AddSubItem(row.Item)
                .SetPermission(users[row.Username], (PermissionFlag)row.Flags);
        }

        foreach (ItemGroupGrantRow row in stored.ItemGroupGrants)
        {
            permissions[(PermissionSection)row.Section]
                .AddSubItem(row.Item)
                .SetPermission(groups[row.GroupName.ToLowerInvariant()], (PermissionFlag)row.Flags);
        }

        ILookup<string, TokenPermissionRow> tokenPermissions =
            stored.TokenPermissions.ToLookup(static row => row.Token);
        ConcurrentDictionary<string, UserSession> sessions = new(1, 10);
        foreach (SessionRow row in stored.Sessions)
        {
            Dictionary<PermissionSection, PermissionFlag>? own = null;
            if ((UserSessionType)row.Type == UserSessionType.ScopedToken)
            {
                own = tokenPermissions[row.Token].ToDictionary(
                    static permission => (PermissionSection)permission.Section,
                    static permission => (PermissionFlag)permission.Flags
                );
            }

            UserSession session = new(row, users[row.Username], own);
            if (!session.HasExpired(_idleTimeoutSeconds))
                sessions.TryAdd(session.Token, session);
        }

        _ssoEnabled = settings.SsoEnabled;
        _ssoAuthority = settings.SsoAuthority is string authority ? new Uri(authority) : null;
        _ssoClientId = settings.SsoClientId;
        _ssoClientSecret = settings.SsoClientSecret;
        _ssoMetadataAddress = settings.SsoMetadataAddress is string metadata ? new Uri(metadata) : null;
        _ssoScopes = new HashSet<string>(stored.SsoScopes.Select(static row => row.Scope));
        _ssoAllowSignup = settings.SsoAllowSignup;
        _ssoAllowSignupOnlyForMappedUsers = settings.SsoAllowSignupOnlyForMappedUsers;
        _ssoGroupMap = stored.SsoGroupMap.Count == 0
            ? null
            : stored.SsoGroupMap.ToDictionary(static row => row.RemoteGroup, static row => row.LocalGroup);

        _groups = groups;
        _users = users;
        _permissions = permissions;
        _sessions = sessions;
    }

    private static InvalidDataException Damaged(string what) =>
        new("porter.db's auth data is damaged: " + what + ". The server won't start on it; restore porter.db.");

    /// <summary>Writes everything, with <see cref="_saveGate"/> held. The timer retries a write that fails.</summary>
    private async Task WriteNowAsync()
    {
        SqliteDataSource database = _database ?? throw new InvalidOperationException("The auth manager isn't open.");

        lock (_pendingLock)
        {
            _savePending = false;
            _lastSeenPending = false;
        }

        try
        {
            await using SqliteConnection connection = await database.OpenConnectionAsync(CancellationToken.None);
            await WriteAsync(connection, CancellationToken.None);
        }
        catch
        {
            lock (_pendingLock)
            {
                _lastSeenPending = true;

                if (!_disposed)
                {
                    _savePending = true;
                    _saveTimer.Change(SaveSoonMilliseconds, Timeout.Infinite);
                }
            }

            throw;
        }
    }

    private void SaveFromTimer() => _ = SaveFromTimerAsync();

    private async Task SaveFromTimerAsync()
    {
        lock (_pendingLock)
        {
            if (!_savePending)
                return;
        }

        try
        {
            await SaveAsync();
        }
        catch (Exception ex)
        {
            _log.Write(ex);
        }
    }

    /// <summary>
    /// Replaces porter.db's auth data with what's in memory, in one transaction. Expired sessions are dropped, and a
    /// membership, grant, or session whose user or group was removed while the write ran is left out.
    /// </summary>
    private async Task WriteAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        await UseFullSyncAsync(connection, cancellationToken);
        await using SqliteTransaction transaction = connection.BeginTransaction();

        await AuthCommands.DeleteUsersAsync(connection, cancellationToken).ExecuteAsync(cancellationToken);
        await AuthCommands.DeleteGroupsAsync(connection, cancellationToken).ExecuteAsync(cancellationToken);
        await AuthCommands.DeleteSectionsAsync(connection, cancellationToken).ExecuteAsync(cancellationToken);
        await AuthCommands.DeleteSsoScopesAsync(connection, cancellationToken).ExecuteAsync(cancellationToken);
        await AuthCommands.DeleteSsoGroupMapAsync(connection, cancellationToken).ExecuteAsync(cancellationToken);

        await AuthCommands.UpsertAuthSettingsAsync(
            connection,
            _idleTimeoutSeconds,
            _ssoEnabled,
            _ssoAuthority?.OriginalString,
            _ssoClientId,
            _ssoClientSecret,
            _ssoMetadataAddress?.OriginalString,
            _ssoAllowSignup,
            _ssoAllowSignupOnlyForMappedUsers,
            cancellationToken
        ).ExecuteAsync(cancellationToken);

        await AuthCommands.InsertSsoScopesAsync(connection, [.. _ssoScopes], cancellationToken)
            .ExecuteAsync(cancellationToken);

        if (_ssoGroupMap is not null)
        {
            foreach (KeyValuePair<string, string> entry in _ssoGroupMap)
            {
                await AuthCommands.InsertSsoGroupMapEntryAsync(connection, entry.Key, entry.Value, cancellationToken)
                    .ExecuteAsync(cancellationToken);
            }
        }

        // A rename files a user or group under its new key before dropping the old one, so only the entry under its
        // current key is written. The sets hold what was written, so nothing below refers to a row that isn't there.
        HashSet<Group> groups = new(ReferenceEqualityComparer.Instance);
        foreach (KeyValuePair<string, Group> entry in _groups)
        {
            Group group = entry.Value;
            if (!entry.Key.Equals(group.Name.ToLowerInvariant(), StringComparison.Ordinal) || !groups.Add(group))
                continue;

            await AuthCommands.InsertGroupAsync(connection, group.Name, group.Description, cancellationToken)
                .ExecuteAsync(cancellationToken);
        }

        HashSet<User> users = new(ReferenceEqualityComparer.Instance);
        foreach (KeyValuePair<string, User> entry in _users)
        {
            User user = entry.Value;
            if (!entry.Key.Equals(user.Username, StringComparison.Ordinal) || !users.Add(user))
                continue;

            await InsertUserAsync(connection, user, cancellationToken);

            List<string> memberOf = [.. user.MemberOfGroups.Where(groups.Contains).Select(static group => group.Name)];
            if (memberOf.Count > 0)
            {
                await AuthCommands.InsertGroupMembersAsync(connection, user.Username, memberOf, cancellationToken)
                    .ExecuteAsync(cancellationToken);
            }
        }

        foreach (Permission permission in _permissions.Values)
            await InsertPermissionAsync(connection, permission, users, groups, cancellationToken);

        foreach (KeyValuePair<string, UserSession> entry in _sessions)
        {
            UserSession session = entry.Value;

            if (session.HasExpired(_idleTimeoutSeconds))
            {
                _sessions.TryRemove(entry.Key, out _);
                continue;
            }

            if (users.Contains(session.User))
                await InsertSessionAsync(connection, session, cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
    }

    /// <summary>
    /// Makes each commit on the connection wait for the disk, so a grant or revocation survives a power cut as well
    /// as a crash. Connections open with synchronous NORMAL, whose last commits a power cut can undo.
    /// </summary>
    /// <remarks>
    /// Not a typed command: the generated validator runs each command inside a transaction, where SQLite refuses to
    /// change this setting.
    /// </remarks>
    private static async Task UseFullSyncAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "PRAGMA synchronous = FULL";
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task InsertUserAsync(
        SqliteConnection connection,
        User user,
        CancellationToken cancellationToken
    )
    {
        await AuthCommands.InsertUserAsync(
            connection,
            user.Username,
            user.DisplayName,
            (long)user.Type,
            user.SsoIdentifier,
            (long)user.PasswordHashType,
            user.PasswordIterations,
            user.PasswordSalt,
            user.PasswordHash,
            user.TOTPKeyUri?.ToString(),
            user.TOTPEnabled,
            user.Disabled,
            user.SessionTimeoutSeconds,
            StoredTime.From(user.PreviousSessionLoggedOn),
            user.PreviousSessionRemoteAddress,
            StoredTime.From(user.RecentSessionLoggedOn),
            user.RecentSessionRemoteAddress,
            cancellationToken
        ).ExecuteAsync(cancellationToken);
    }

    private static async Task InsertPermissionAsync(
        SqliteConnection connection,
        Permission permission,
        HashSet<User> users,
        HashSet<Group> groups,
        CancellationToken cancellationToken
    )
    {
        long section = (long)permission.Section;
        await AuthCommands.InsertSectionAsync(connection, section, cancellationToken).ExecuteAsync(cancellationToken);

        foreach (KeyValuePair<User, PermissionFlag> grant in permission.UserPermissions)
        {
            if (!users.Contains(grant.Key))
                continue;

            await AuthCommands.InsertSectionUserGrantAsync(
                connection,
                section,
                grant.Key.Username,
                (long)grant.Value,
                cancellationToken
            ).ExecuteAsync(cancellationToken);
        }

        foreach (KeyValuePair<Group, PermissionFlag> grant in permission.GroupPermissions)
        {
            if (!groups.Contains(grant.Key))
                continue;

            await AuthCommands.InsertSectionGroupGrantAsync(
                connection,
                section,
                grant.Key.Name,
                (long)grant.Value,
                cancellationToken
            ).ExecuteAsync(cancellationToken);
        }

        foreach (KeyValuePair<string, Permission> item in permission.SubItemPermissions)
        {
            await AuthCommands.InsertSectionItemAsync(connection, section, item.Key, cancellationToken)
                .ExecuteAsync(cancellationToken);

            foreach (KeyValuePair<User, PermissionFlag> grant in item.Value.UserPermissions)
            {
                if (!users.Contains(grant.Key))
                    continue;

                await AuthCommands.InsertItemUserGrantAsync(
                    connection,
                    section,
                    item.Key,
                    grant.Key.Username,
                    (long)grant.Value,
                    cancellationToken
                ).ExecuteAsync(cancellationToken);
            }

            foreach (KeyValuePair<Group, PermissionFlag> grant in item.Value.GroupPermissions)
            {
                if (!groups.Contains(grant.Key))
                    continue;

                await AuthCommands.InsertItemGroupGrantAsync(
                    connection,
                    section,
                    item.Key,
                    grant.Key.Name,
                    (long)grant.Value,
                    cancellationToken
                ).ExecuteAsync(cancellationToken);
            }
        }
    }

    private static async Task InsertSessionAsync(
        SqliteConnection connection,
        UserSession session,
        CancellationToken cancellationToken
    )
    {
        await AuthCommands.InsertSessionAsync(
            connection,
            session.Token,
            (long)session.Type,
            session.TokenName,
            session.User.Username,
            StoredTime.From(session.LastSeen),
            session.LastSeenRemoteAddress,
            session.LastSeenUserAgent,
            session.RecordsCreatedAt ? StoredTime.From(session.CreatedAt) : null,
            (long)session.SignInMethod,
            StoredTime.From(session.ExpiresAt),
            cancellationToken
        ).ExecuteAsync(cancellationToken);

        if (session.Type != UserSessionType.ScopedToken)
            return;

        foreach (KeyValuePair<PermissionSection, PermissionFlag> permission in session.TokenPermissions)
        {
            await AuthCommands.InsertTokenPermissionAsync(
                connection,
                session.Token,
                (long)permission.Key,
                (long)permission.Value,
                cancellationToken
            ).ExecuteAsync(cancellationToken);
        }
    }

    /// <summary>Every auth row porter.db holds.</summary>
    private sealed record StoredAuth(
        AuthSettingsRow? Settings,
        List<SsoScopeRow> SsoScopes,
        List<SsoGroupMapRow> SsoGroupMap,
        List<GroupRow> Groups,
        List<UserRow> Users,
        List<GroupMemberRow> Members,
        List<SectionRow> Sections,
        List<SectionUserGrantRow> SectionUserGrants,
        List<SectionGroupGrantRow> SectionGroupGrants,
        List<SectionItemRow> Items,
        List<ItemUserGrantRow> ItemUserGrants,
        List<ItemGroupGrantRow> ItemGroupGrants,
        List<SessionRow> Sessions,
        List<TokenPermissionRow> TokenPermissions
    )
    {
        public bool IsEmpty =>
            (SsoScopes.Count == 0) && (SsoGroupMap.Count == 0) && (Groups.Count == 0) && (Users.Count == 0)
            && (Sections.Count == 0) && (Sessions.Count == 0);

        public static async Task<StoredAuth> ReadAsync(SqliteConnection connection, CancellationToken cancellationToken)
        {
            // One read transaction, so every table is read as of the same commit.
            await using SqliteTransaction transaction = connection.BeginTransaction(deferred: true);
            SqliteConnection c = connection;
            CancellationToken ct = cancellationToken;

            return new StoredAuth(
                await AuthCommands.SelectAuthSettingsAsync(c, ct).FirstOrDefaultAsync(ct),
                await AuthCommands.SelectSsoScopesAsync(c, ct).ToListAsync(ct),
                await AuthCommands.SelectSsoGroupMapAsync(c, ct).ToListAsync(ct),
                await AuthCommands.SelectGroupsAsync(c, ct).ToListAsync(ct),
                await AuthCommands.SelectUsersAsync(c, ct).ToListAsync(ct),
                await AuthCommands.SelectGroupMembersAsync(c, ct).ToListAsync(ct),
                await AuthCommands.SelectSectionsAsync(c, ct).ToListAsync(ct),
                await AuthCommands.SelectSectionUserGrantsAsync(c, ct).ToListAsync(ct),
                await AuthCommands.SelectSectionGroupGrantsAsync(c, ct).ToListAsync(ct),
                await AuthCommands.SelectSectionItemsAsync(c, ct).ToListAsync(ct),
                await AuthCommands.SelectItemUserGrantsAsync(c, ct).ToListAsync(ct),
                await AuthCommands.SelectItemGroupGrantsAsync(c, ct).ToListAsync(ct),
                await AuthCommands.SelectSessionsAsync(c, ct).ToListAsync(ct),
                await AuthCommands.SelectTokenPermissionsAsync(c, ct).ToListAsync(ct)
            );
        }
    }
}
