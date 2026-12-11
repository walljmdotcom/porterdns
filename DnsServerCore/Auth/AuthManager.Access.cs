#nullable enable

using System;
using System.Collections.Generic;

namespace DnsServerCore.Auth;

sealed partial class AuthManager
{
    /// <summary>
    /// Raised after a session or token is removed: signed out, revoked, or ended with its user's other sessions.
    /// </summary>
    public event Action<UserSession>? SessionEnded;

    /// <summary>
    /// The flags <paramref name="user"/> holds on <paramref name="section"/> through their own grants and their
    /// groups'.
    /// </summary>
    public PermissionFlag FlagsOf(PermissionSection section, User user)
    {
        PermissionFlag flags = PermissionFlag.None;

        foreach (PermissionFlag flag in (ReadOnlySpan<PermissionFlag>)
            [PermissionFlag.View, PermissionFlag.Modify, PermissionFlag.Delete])
        {
            if (IsPermitted(section, user, flag))
                flags |= flag;
        }

        return flags;
    }

    /// <summary>
    /// Whether a caller holds <paramref name="flag"/> on <paramref name="section"/>. A token holds a flag only when
    /// both its own set and its maker's current permissions hold it, and nothing while its maker is disabled.
    /// </summary>
    public bool IsPermitted(PermissionSection section, UserSession caller, PermissionFlag flag)
    {
        if (caller.User is not User user || user.Disabled)
            return false;

        return caller.TokenAllows(section, flag) && IsPermitted(section, user, flag);
    }

    /// <summary>
    /// Makes an /api/v1 token for <paramref name="maker"/>, keyed by the hash of its secret.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// The set holds a flag the maker lacks, or the maker is disabled.
    /// </exception>
    public UserSession CreateScopedToken(
        string tokenHash,
        string name,
        User maker,
        IReadOnlyDictionary<PermissionSection, PermissionFlag> permissions,
        DateTime? expiresAt
    )
    {
        if (maker.Disabled)
            throw new InvalidOperationException("A disabled user can't make a token.");

        foreach (KeyValuePair<PermissionSection, PermissionFlag> permission in permissions)
        {
            if ((permission.Value & ~FlagsOf(permission.Key, maker)) != PermissionFlag.None)
                throw new InvalidOperationException("A token can't hold a flag its maker lacks.");
        }

        UserSession token = new(tokenHash, name, maker, permissions, expiresAt);

        if (!_sessions.TryAdd(token.Token, token))
            throw new InvalidOperationException("A token with this key already exists.");

        return token;
    }

    /// <summary>
    /// Gives an /api/v1 token a new name, permission set, and expiry. Its next request holds the new set, still only
    /// where its maker holds the flag too, and a stream it has open sees the change at its next event.
    /// </summary>
    /// <param name="editor">
    /// Who is making the change. The set may keep a flag the token already holds, but may add only flags the editor
    /// holds.
    /// </param>
    /// <exception cref="InvalidOperationException">
    /// The set adds a flag the editor lacks, or <paramref name="token"/> isn't an /api/v1 token.
    /// </exception>
    public void EditScopedToken(
        UserSession token,
        User editor,
        string name,
        IReadOnlyDictionary<PermissionSection, PermissionFlag> permissions,
        DateTime? expiresAt
    )
    {
        IReadOnlyDictionary<PermissionSection, PermissionFlag> held = token.TokenPermissions
            ?? throw new InvalidOperationException("Only an /api/v1 token can be edited.");

        foreach (KeyValuePair<PermissionSection, PermissionFlag> permission in permissions)
        {
            PermissionFlag added = permission.Value & ~held.GetValueOrDefault(permission.Key);

            if ((added & ~FlagsOf(permission.Key, editor)) != PermissionFlag.None)
                throw new InvalidOperationException("A token can't be given a flag its editor lacks.");
        }

        token.ReplaceTokenTerms(name, permissions, expiresAt);
    }

    /// <summary>
    /// Replaces the grants on a section, or on one item in it such as a zone. Administrators always keep every flag,
    /// as do DNS Administrators on zones and DHCP Administrators on DHCP, so no one can lock everyone out.
    /// </summary>
    /// <returns>The section's or item's grants, or null when the item has none to replace.</returns>
    public Permission? ReplaceGrants(
        PermissionSection section,
        string? subItemName,
        IReadOnlyDictionary<User, PermissionFlag> users,
        IReadOnlyDictionary<Group, PermissionFlag> groups
    )
    {
        Permission sectionGrants = _permissions.GetOrAdd(section, static key => new Permission(key));
        Permission? grants = subItemName is null ? sectionGrants : sectionGrants.GetSubItemPermission(subItemName);

        if (grants is null)
            return null;

        Dictionary<Group, PermissionFlag> keptGroups = new(groups);
        KeepFullGrant(keptGroups, Group.ADMINISTRATORS);

        if (section == PermissionSection.Zones)
            KeepFullGrant(keptGroups, Group.DNS_ADMINISTRATORS);
        else if (section == PermissionSection.DhcpServer)
            KeepFullGrant(keptGroups, Group.DHCP_ADMINISTRATORS);

        grants.SyncPermissions(users);
        grants.SyncPermissions(keptGroups);
        return grants;
    }

    private void KeepFullGrant(Dictionary<Group, PermissionFlag> groups, string name)
    {
        if (GetGroup(name) is Group group)
            groups[group] = PermissionFlag.ViewModifyDelete;
    }
}
