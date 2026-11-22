#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using DnsServerCore.Auth;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace DnsServerCore.Api;

internal sealed record CreateUserRequest(
    string? Username,
    string? DisplayName,
    string? Password,
    IReadOnlyList<string>? Groups
);

internal sealed record UserResponse(
    string Username,
    string DisplayName,
    ApiUserType Type,
    bool Disabled,
    bool TotpEnabled,
    IReadOnlyList<string> Groups,
    DateTime? LastSignInAt,
    string? LastSignInFrom
);

internal sealed record UserDetailResponse(
    string Username,
    string DisplayName,
    ApiUserType Type,
    bool Disabled,
    bool TotpEnabled,
    IReadOnlyList<string> Groups,
    DateTime? LastSignInAt,
    string? LastSignInFrom,
    IReadOnlyDictionary<string, SectionFlags> Permissions
);

/// <summary>How /api/v1 shows users and their groups.</summary>
internal static class ApiUsers
{
    public static ApiUserType TypeOf(User user) =>
        user.Type == UserType.RemoteSSO ? ApiUserType.Keycloak : ApiUserType.Local;

    public static List<string> GroupNamesOf(User user)
    {
        List<string> groups = [.. user.MemberOfGroups.Select(static group => group.Name)];
        groups.Sort(StringComparer.OrdinalIgnoreCase);
        return groups;
    }

    /// <summary>Upstream's four groups, which can't be renamed or deleted.</summary>
    public static bool IsBuiltIn(Group group) =>
        group.Name.ToLowerInvariant() is "everyone" or "administrators" or "dns administrators"
            or "dhcp administrators";

    public static UserResponse Describe(User user) =>
        new(
            user.Username,
            user.DisplayName,
            TypeOf(user),
            user.Disabled,
            user.TOTPEnabled,
            GroupNamesOf(user),
            LastSignInAt(user),
            LastSignInAt(user) is null ? null : user.RecentSessionRemoteAddress?.ToString()
        );

    public static UserDetailResponse DescribeInDetail(User user, AuthManager authManager) =>
        new(
            user.Username,
            user.DisplayName,
            TypeOf(user),
            user.Disabled,
            user.TOTPEnabled,
            GroupNamesOf(user),
            LastSignInAt(user),
            LastSignInAt(user) is null ? null : user.RecentSessionRemoteAddress?.ToString(),
            ApiSections.Map((section, flag) => authManager.IsPermitted(section, user, flag))
        );

    private static DateTime? LastSignInAt(User user) =>
        user.RecentSessionLoggedOn > DateTime.UnixEpoch ? user.RecentSessionLoggedOn : null;
}

/// <summary>
/// Users under /api/v1/users, in the administration section. Only a console session may change them, since a token
/// can't change who has access.
/// </summary>
internal sealed class UserEndpoints
{
    private readonly IApiHost _host;

    private UserEndpoints(IApiHost host)
    {
        _host = host;
    }

    public static void Map(RouteGroupBuilder api, IApiHost host)
    {
        UserEndpoints endpoints = new(host);
        RouteGroupBuilder users = api.MapGroup("/users").RequireSection(PermissionSection.Administration);

        users.MapGet("", endpoints.List);
        users.MapGet("/{username}", endpoints.Get);

        // Creating a user or changing one's password or groups confers access, so every write needs the delete
        // flag, as changing a grant does. With modify alone a caller could join Administrators.
        users.MapPost("", endpoints.CreateAsync)
            .RequirePermission(PermissionSection.Administration, PermissionFlag.Delete)
            .RequireConsoleSession();
        users.MapPatch("/{username}", endpoints.UpdateAsync)
            .RequirePermission(PermissionSection.Administration, PermissionFlag.Delete)
            .RequireConsoleSession();
        users.MapDelete("/{username}", endpoints.DeleteAsync).RequireConsoleSession();
    }

    private IResult List()
    {
        List<User> users = [.. _host.AuthManager.Users];
        users.Sort();

        return ApiJson.Ok(new ItemsResponse<UserResponse>([.. users.Select(ApiUsers.Describe)]));
    }

    private IResult Get(string username)
    {
        AuthManager authManager = _host.AuthManager;
        if (FindUser(authManager, username) is not User user)
            return ApiProblem.NotFound();

        return ApiJson.Ok(ApiUsers.DescribeInDetail(user, authManager));
    }

    /// <summary>Creates a local user. Keycloak users are created at their first sign-in.</summary>
    private async Task<IResult> CreateAsync(HttpContext context, CancellationToken cancellationToken)
    {
        UserSession caller = ApiCaller.Require(context);
        CreateUserRequest body = await ApiJson.ReadBodyAsync<CreateUserRequest>(context.Request, cancellationToken);
        AuthManager authManager = _host.AuthManager;

        Dictionary<string, string[]> errors = new(StringComparer.Ordinal);

        if (string.IsNullOrEmpty(body.Username))
            errors["username"] = ["Enter a username."];
        else if (!User.IsUsernameValid(body.Username))
            errors["username"] = ["Use letters, digits, '@', '-', '_', and '.', up to 255 characters."];

        if (string.IsNullOrEmpty(body.Password))
            errors["password"] = ["Enter a password."];

        if ((body.DisplayName is not null) && (body.DisplayName.Length > 255))
            errors["displayName"] = ["Use at most 255 characters."];

        List<Group> groups = ResolveGroups(authManager, body.Groups ?? [], errors);

        if ((body.Username is not string username) || (body.Password is not string password) || (errors.Count > 0))
            return ApiProblem.ValidationFailed(errors);

        if (authManager.GetUser(username) is not null)
            return ApiProblem.Conflict("A user with that name already exists.");

        User user;
        try
        {
            user = authManager.CreateUser(body.DisplayName ?? username, username, password);
        }
        catch (DnsWebServiceException)
        {
            return ApiProblem.Conflict("The user couldn't be created: the name is taken or there are 255 users.");
        }

        foreach (Group group in groups)
            user.AddToGroup(group);

        await authManager.SaveAsync();
        _host.Log.Write(
            _host.GetClientEndPoint(context),
            "[" + caller.User.Username + "] User account was created with username: " + user.Username
        );

        return ApiJson.Created(ApiUsers.DescribeInDetail(user, authManager));
    }

    /// <summary>
    /// Applies a merge patch to a user. Every field is checked before any is applied. Keycloak owns a Keycloak
    /// user's name, password, and two-factor sign-in, and the group map owns their groups when one is set.
    /// </summary>
    private async Task<IResult> UpdateAsync(HttpContext context, string username, CancellationToken cancellationToken)
    {
        UserSession caller = ApiCaller.Require(context);
        AuthManager authManager = _host.AuthManager;

        if (FindUser(authManager, username) is not User user)
            return ApiProblem.NotFound();

        MergePatch patch = await ApiJson.ReadMergePatchAsync(context.Request, cancellationToken);
        Dictionary<string, string[]> errors = patch.Errors;
        bool local = user.Type == UserType.Local;
        bool self = caller.User.Equals(user);

        string? newUsername = null;
        if (patch.TryGetString("username", false, out string? requestedUsername) && (requestedUsername is not null)
            && !requestedUsername.Equals(user.Username, StringComparison.OrdinalIgnoreCase))
        {
            if (!local)
                errors["username"] = ["Keycloak owns this user's name."];
            else if (!User.IsUsernameValid(requestedUsername))
                errors["username"] = ["Use letters, digits, '@', '-', '_', and '.', up to 255 characters."];
            else
                newUsername = requestedUsername;
        }

        bool changeDisplayName = false;
        if (patch.TryGetString("displayName", true, out string? displayName)
            && !string.Equals(displayName ?? user.Username, user.DisplayName, StringComparison.Ordinal))
        {
            if (!local)
                errors["displayName"] = ["Keycloak owns this user's name."];
            else if ((displayName is not null) && (displayName.Length > 255))
                errors["displayName"] = ["Use at most 255 characters."];
            else
                changeDisplayName = true;
        }

        string? newPassword = null;
        if (patch.TryGetString("password", false, out string? password))
        {
            if (!local)
                errors["password"] = ["Keycloak owns this user's password."];
            else if (string.IsNullOrEmpty(password))
                errors["password"] = ["Enter a password."];
            else
                newPassword = password;
        }

        if ((newUsername is not null) && (newPassword is null)
            && (user.PasswordHashType == UserPasswordHashType.OldScheme))
        {
            errors["username"] = ["This user's password is stored the old way. Set a new password with the rename."];
        }

        bool disableTotp = false;
        if (patch.TryGetBoolean("totpEnabled", out bool totpEnabled) && (totpEnabled != user.TOTPEnabled))
        {
            if (totpEnabled)
                errors["totpEnabled"] = ["Only the user can turn two-factor sign-in on."];
            else
                disableTotp = true;
        }

        Dictionary<string, Group>? groups = null;
        if (patch.TryGetStrings("groups", out List<string> groupNames))
        {
            groups = ResolveGroups(authManager, groupNames, errors).ToDictionary(
                static group => group.Name.ToLowerInvariant(),
                StringComparer.Ordinal
            );

            AddRequiredGroups(authManager, groups, self);

            bool changed = (groups.Count != user.MemberOfGroups.Count)
                || !user.MemberOfGroups.All(groups.ContainsValue);

            if (!changed)
                groups = null;
            else if (!local && authManager.SsoManagedGroups)
                errors["groups"] = ["The sign-in group map sets this user's groups."];
        }

        bool? disabled = null;
        if (patch.TryGetBoolean("disabled", out bool requestedDisabled) && (requestedDisabled != user.Disabled))
            disabled = requestedDisabled;

        if (errors.Count > 0)
            return ApiProblem.ValidationFailed(errors);

        if ((disabled == true) && self)
            return ApiProblem.Conflict("You can't disable your own account.");

        if ((newUsername is not null) && (authManager.GetUser(newUsername) is not null))
            return ApiProblem.Conflict("A user with that name already exists.");

        if (newPassword is not null)
            authManager.SetPassword(user, newPassword, caller);

        if (newUsername is not null)
            authManager.ChangeUsername(user, newUsername);

        if (changeDisplayName)
            user.DisplayName = displayName;

        if (disableTotp)
            authManager.DisableTotp(user);

        if (groups is not null)
            user.SyncGroups(groups);

        if (disabled is bool disable)
        {
            user.Disabled = disable;

            if (disable)
                authManager.EndSignedInSessions(user, null);
        }

        await authManager.SaveAsync();
        _host.Log.Write(
            _host.GetClientEndPoint(context),
            "[" + caller.User.Username + "] User account details were updated for user: " + username
        );

        return ApiJson.Ok(ApiUsers.DescribeInDetail(user, authManager));
    }

    /// <summary>Deletes a user with their sessions, tokens, and grants. Your own account can't be deleted.</summary>
    private async Task<IResult> DeleteAsync(HttpContext context, string username)
    {
        UserSession caller = ApiCaller.Require(context);
        AuthManager authManager = _host.AuthManager;

        if (FindUser(authManager, username) is not User user)
            return ApiProblem.NotFound();

        if (caller.User.Equals(user))
            return ApiProblem.Conflict("You can't delete your own account.");

        if (!authManager.DeleteUser(user.Username))
            return ApiProblem.NotFound();

        await authManager.SaveAsync();
        IPEndPoint client = _host.GetClientEndPoint(context);
        _host.Log.Write(client, "[" + caller.User.Username + "] User account was deleted: " + user.Username);

        return TypedResults.NoContent();
    }

    private static User? FindUser(AuthManager authManager, string username) =>
        User.IsUsernameValid(username) ? authManager.GetUser(username) : null;

    /// <summary>Finds each named group, and adds an error for each that doesn't exist.</summary>
    private static List<Group> ResolveGroups(
        AuthManager authManager,
        IEnumerable<string> names,
        Dictionary<string, string[]> errors
    )
    {
        List<Group> groups = [];
        List<string> missing = [];

        foreach (string name in names)
        {
            if (!string.IsNullOrEmpty(name) && (name.Length <= 255) && (authManager.GetGroup(name) is Group group))
                groups.Add(group);
            else
                missing.Add(name ?? "");
        }

        if (missing.Count > 0)
            errors["groups"] = [.. missing.Select(static name => "No group is named '" + name + "'.")];

        return groups;
    }

    /// <summary>
    /// Every user stays in Everyone, and an administrator editing their own groups stays in Administrators, so they
    /// can't lock themselves out.
    /// </summary>
    private static void AddRequiredGroups(AuthManager authManager, Dictionary<string, Group> groups, bool self)
    {
        if (authManager.GetGroup(Group.EVERYONE) is Group everyone)
            groups[everyone.Name.ToLowerInvariant()] = everyone;

        if (self && (authManager.GetGroup(Group.ADMINISTRATORS) is Group administrators))
            groups[administrators.Name.ToLowerInvariant()] = administrators;
    }
}
