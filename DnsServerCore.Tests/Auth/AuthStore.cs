using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using DnsServerCore.Auth;
using DnsServerCore.Data;
using JMW.Database.Sqlite.Abstractions;
using Microsoft.Data.Sqlite;
using Xunit;

namespace DnsServerCore.Tests.Auth;

/// <summary>An auth manager opened over porter.db in a config folder, as the web service opens it at start.</summary>
internal static class AuthStore
{
    /// <summary>Opens porter.db and loads the auth manager from it, importing or making defaults.</summary>
    public static async Task<AuthManager> OpenAsync(ConfigFolder folder, LogManager log)
    {
        DataStore data = await DataStore.OpenAsync(folder.Path, TestContext.Current.CancellationToken);
        AuthManager auth = new(folder.Path, log);
        await auth.OpenAsync(data.Porter, TestContext.Current.CancellationToken);
        return auth;
    }

    /// <summary>
    /// Runs <paramref name="sql"/> against porter.db, or the database named, on its own connection and returns every
    /// row.
    /// </summary>
    public static async Task<List<object?[]>> RowsAsync(
        string configFolder,
        string sql,
        DatabaseName file = DatabaseName.Porter
    )
    {
        SqliteConnectionStringBuilder connectionString = new()
        {
            DataSource = Path.Combine(configFolder, DataStore.FileName(file)),
            Mode = SqliteOpenMode.ReadWrite,
            Pooling = false,
        };

        SqliteDataSource database = new(connectionString.ToString());
        await using SqliteConnection connection =
            await database.OpenConnectionAsync(TestContext.Current.CancellationToken);
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = sql;
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(TestContext.Current.CancellationToken);

        List<object?[]> rows = [];
        while (await reader.ReadAsync(TestContext.Current.CancellationToken))
        {
            object?[] row = new object?[reader.FieldCount];
            for (int i = 0; i < row.Length; i++)
                row[i] = await reader.IsDBNullAsync(i, TestContext.Current.CancellationToken) ? null : reader.GetValue(i);

            rows.Add(row);
        }

        return rows;
    }

    /// <summary>
    /// Every user, group, membership, grant, session, token, and sign-in setting the manager holds, one line each,
    /// sorted, so two managers compare equal exactly when they hold the same auth data. Times are to the millisecond,
    /// as porter.db keeps them.
    /// </summary>
    public static List<string> Describe(AuthManager auth)
    {
        List<string> lines =
        [
            "idle " + auth.IdleTimeoutSeconds,
            string.Join(
                "|",
                "sso",
                auth.SsoEnabled,
                auth.SsoAuthority?.OriginalString,
                auth.SsoClientId,
                auth.SsoClientSecret,
                auth.SsoMetadataAddress?.OriginalString,
                auth.SsoAllowSignup,
                auth.SsoAllowSignupOnlyForMappedUsers
            ),
            "scopes " + Joined(auth.SsoScopes),
            "map " + (auth.SsoGroupMap is null
                ? "none"
                : Joined(auth.SsoGroupMap.Select(static e => e.Key + ">" + e.Value))),
        ];

        foreach (Group group in auth.Groups)
            lines.Add("group " + group.Name + "|" + group.Description);

        foreach (User user in auth.Users)
        {
            lines.Add(
                string.Join(
                    "|",
                    "user " + user.Username,
                    user.DisplayName,
                    user.Type,
                    user.SsoIdentifier,
                    user.PasswordHashType,
                    user.PasswordIterations,
                    user.PasswordSalt is null ? null : Convert.ToHexString(user.PasswordSalt),
                    user.PasswordHash,
                    user.TOTPKeyUri?.ToString(),
                    user.TOTPEnabled,
                    user.Disabled,
                    user.SessionTimeoutSeconds,
                    Ms(user.PreviousSessionLoggedOn),
                    user.PreviousSessionRemoteAddress,
                    Ms(user.RecentSessionLoggedOn),
                    user.RecentSessionRemoteAddress,
                    Joined(user.MemberOfGroups.Select(static group => group.Name))
                )
            );
        }

        foreach (Permission section in auth.Permissions)
        {
            string prefix = "section " + section.Section;
            lines.Add(prefix);
            AddGrants(lines, prefix, section);

            foreach (KeyValuePair<string, Permission> item in section.SubItemPermissions)
            {
                string itemPrefix = prefix + " item '" + item.Key + "'";
                lines.Add(itemPrefix);
                AddGrants(lines, itemPrefix, item.Value);
            }
        }

        foreach (UserSession session in auth.Sessions)
        {
            lines.Add(
                string.Join(
                    "|",
                    "session " + session.Token,
                    session.Type,
                    session.TokenName,
                    session.User.Username,
                    Ms(session.LastSeen),
                    session.LastSeenRemoteAddress,
                    session.LastSeenUserAgent,
                    Ms(session.CreatedAt),
                    session.SignInMethod,
                    session.ExpiresAt is DateTime expiresAt ? Ms(expiresAt) : "never",
                    session.TokenPermissions is null
                        ? "all"
                        : Joined(session.TokenPermissions.Select(static p => p.Key + ":" + p.Value))
                )
            );
        }

        lines.Sort(StringComparer.Ordinal);
        return lines;
    }

    private static void AddGrants(List<string> lines, string prefix, Permission permission)
    {
        foreach (KeyValuePair<User, PermissionFlag> grant in permission.UserPermissions)
            lines.Add(prefix + " user " + grant.Key.Username + " " + grant.Value);

        foreach (KeyValuePair<Group, PermissionFlag> grant in permission.GroupPermissions)
            lines.Add(prefix + " group " + grant.Key.Name + " " + grant.Value);
    }

    private static long Ms(DateTime time) => StoredTime.From(time).ToUnixTimeMilliseconds();

    private static string Joined(IEnumerable<string> items) => string.Join(",", items.Order(StringComparer.Ordinal));

    /// <summary>Runs a statement that returns no rows against porter.db, such as one that damages it.</summary>
    public static async Task ExecuteAsync(string configFolder, string sql)
    {
        if ((await RowsAsync(configFolder, sql)).Count != 0)
            throw new InvalidOperationException("The statement returned rows.");
    }
}
