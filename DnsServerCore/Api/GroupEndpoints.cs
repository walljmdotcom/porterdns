#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DnsServerCore.Auth;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace DnsServerCore.Api;

internal sealed record CreateGroupRequest(string? Name, string? Description);

internal sealed record GroupResponse(string Name, string Description, int MemberCount, bool BuiltIn);

internal sealed record GroupDetailResponse(
    string Name,
    string Description,
    int MemberCount,
    bool BuiltIn,
    IReadOnlyList<string> Members
);

/// <summary>
/// Groups under /api/v1/groups, in the administration section. Only a console session may change them. The four
/// built-in groups can't be renamed or deleted, and Everyone's members can't change.
/// </summary>
internal sealed class GroupEndpoints
{
    private readonly IApiHost _host;

    private GroupEndpoints(IApiHost host)
    {
        _host = host;
    }

    public static void Map(RouteGroupBuilder api, IApiHost host)
    {
        GroupEndpoints endpoints = new(host);
        RouteGroupBuilder groups = api.MapGroup("/groups").RequireSection(PermissionSection.Administration);

        groups.MapGet("", endpoints.List);
        groups.MapGet("/{name}", endpoints.Get);

        // Changing a group's members confers its grants, so every write needs the delete flag, as changing a grant
        // does. With modify alone a caller could add themselves to Administrators.
        groups.MapPost("", endpoints.CreateAsync)
            .RequirePermission(PermissionSection.Administration, PermissionFlag.Delete)
            .RequireConsoleSession();
        groups.MapPatch("/{name}", endpoints.UpdateAsync)
            .RequirePermission(PermissionSection.Administration, PermissionFlag.Delete)
            .RequireConsoleSession();
        groups.MapDelete("/{name}", endpoints.DeleteAsync).RequireConsoleSession();
    }

    private IResult List()
    {
        AuthManager authManager = _host.AuthManager;
        List<Group> groups = [.. authManager.Groups];
        groups.Sort();

        return ApiJson.Ok(
            new ItemsResponse<GroupResponse>(
                [.. groups.Select(group => new GroupResponse(
                    group.Name,
                    group.Description,
                    authManager.GetGroupMembers(group).Count,
                    ApiUsers.IsBuiltIn(group)
                ))]
            )
        );
    }

    private IResult Get(string name)
    {
        AuthManager authManager = _host.AuthManager;
        if (FindGroup(authManager, name) is not Group group)
            return ApiProblem.NotFound();

        return ApiJson.Ok(Describe(authManager, group));
    }

    private async Task<IResult> CreateAsync(HttpContext context, CancellationToken cancellationToken)
    {
        UserSession caller = ApiCaller.Require(context);
        CreateGroupRequest body = await ApiJson.ReadBodyAsync<CreateGroupRequest>(context.Request, cancellationToken);
        AuthManager authManager = _host.AuthManager;

        Dictionary<string, string[]> errors = new(StringComparer.Ordinal);
        string? name = body.Name?.Trim();

        if (string.IsNullOrEmpty(name))
            errors["name"] = ["Enter a name."];
        else if (name.Length > 255)
            errors["name"] = ["Use at most 255 characters."];

        if ((body.Description is not null) && (body.Description.Length > 255))
            errors["description"] = ["Use at most 255 characters."];

        if ((name is null) || (errors.Count > 0))
            return ApiProblem.ValidationFailed(errors);

        if (authManager.GetGroup(name) is not null)
            return ApiProblem.Conflict("A group with that name already exists.");

        Group group;
        try
        {
            group = authManager.CreateGroup(name, body.Description ?? "");
        }
        catch (DnsWebServiceException)
        {
            return ApiProblem.Conflict("The group couldn't be created: the name is taken or there are 255 groups.");
        }

        await authManager.SaveAsync();
        _host.Log.Write(
            _host.GetClientEndPoint(context),
            "[" + caller.User.Username + "] Group was created with name: " + group.Name
        );

        return ApiJson.Created(Describe(authManager, group));
    }

    /// <summary>
    /// Applies a merge patch to a group. Members are usernames; a Keycloak user can't join while the sign-in group map
    /// sets their groups, and an administrator setting Administrators' members stays in it.
    /// </summary>
    private async Task<IResult> UpdateAsync(HttpContext context, string name, CancellationToken cancellationToken)
    {
        UserSession caller = ApiCaller.Require(context);
        AuthManager authManager = _host.AuthManager;

        if (FindGroup(authManager, name) is not Group group)
            return ApiProblem.NotFound();

        MergePatch patch = await ApiJson.ReadMergePatchAsync(context.Request, cancellationToken);
        Dictionary<string, string[]> errors = patch.Errors;
        bool builtIn = ApiUsers.IsBuiltIn(group);

        string? newName = null;
        if (patch.TryGetString("name", false, out string? requestedName) && (requestedName is not null)
            && !string.Equals(requestedName.Trim(), group.Name, StringComparison.Ordinal))
        {
            newName = requestedName.Trim();

            if (newName.Length is 0 or > 255)
                errors["name"] = ["Use 1 to 255 characters."];
        }

        bool changeDescription = false;
        if (patch.TryGetString("description", true, out string? description)
            && !string.Equals(description ?? "", group.Description, StringComparison.Ordinal))
        {
            if ((description is not null) && (description.Length > 255))
                errors["description"] = ["Use at most 255 characters."];
            else
                changeDescription = true;
        }

        Dictionary<string, User>? members = null;
        if (patch.TryGetStrings("members", out List<string> usernames))
        {
            members = new Dictionary<string, User>(StringComparer.Ordinal);
            List<string> problems = [];

            foreach (string username in usernames)
            {
                if (!User.IsUsernameValid(username) || (authManager.GetUser(username) is not User user))
                    problems.Add("No user is named '" + username + "'.");
                else if ((user.Type != UserType.Local) && authManager.SsoManagedGroups && !user.IsMemberOfGroup(group))
                    problems.Add("The sign-in group map sets " + user.Username + "'s groups.");
                else
                    members[user.Username] = user;
            }

            if (problems.Count > 0)
                errors["members"] = [.. problems];

            if (group.Name.Equals(Group.ADMINISTRATORS, StringComparison.OrdinalIgnoreCase))
                members[caller.User.Username] = caller.User;

            List<User> current = authManager.GetGroupMembers(group);
            if ((current.Count == members.Count) && current.All(user => members.ContainsKey(user.Username)))
                members = null;
        }

        if (errors.Count > 0)
            return ApiProblem.ValidationFailed(errors);

        if ((newName is not null) && builtIn)
            return ApiProblem.Conflict("A built-in group can't be renamed.");

        if ((members is not null) && group.Name.Equals(Group.EVERYONE, StringComparison.OrdinalIgnoreCase))
            return ApiProblem.Conflict("Everyone's members can't change.");

        if ((newName is not null) && !newName.Equals(group.Name, StringComparison.OrdinalIgnoreCase)
            && (authManager.GetGroup(newName) is not null))
        {
            return ApiProblem.Conflict("A group with that name already exists.");
        }

        if (newName is not null)
            authManager.RenameGroup(group, newName);

        if (changeDescription)
            group.Description = description;

        if (members is not null)
            authManager.SyncGroupMembers(group, members);

        await authManager.SaveAsync();
        _host.Log.Write(
            _host.GetClientEndPoint(context),
            "[" + caller.User.Username + "] Group details were updated for group: " + name
        );

        return ApiJson.Ok(Describe(authManager, group));
    }

    /// <summary>Removes a group from its members and drops its grants.</summary>
    private async Task<IResult> DeleteAsync(HttpContext context, string name)
    {
        UserSession caller = ApiCaller.Require(context);
        AuthManager authManager = _host.AuthManager;

        if (FindGroup(authManager, name) is not Group group)
            return ApiProblem.NotFound();

        if (ApiUsers.IsBuiltIn(group))
            return ApiProblem.Conflict("A built-in group can't be deleted.");

        if (!authManager.DeleteGroup(group.Name))
            return ApiProblem.NotFound();

        await authManager.SaveAsync();
        _host.Log.Write(
            _host.GetClientEndPoint(context),
            "[" + caller.User.Username + "] Group was deleted: " + group.Name
        );

        return TypedResults.NoContent();
    }

    private static Group? FindGroup(AuthManager authManager, string name) =>
        name.Length is > 0 and <= 255 ? authManager.GetGroup(name) : null;

    private static GroupDetailResponse Describe(AuthManager authManager, Group group)
    {
        List<string> members = [.. authManager.GetGroupMembers(group).Select(static user => user.Username)];
        members.Sort(StringComparer.Ordinal);

        return new GroupDetailResponse(
            group.Name,
            group.Description,
            members.Count,
            ApiUsers.IsBuiltIn(group),
            members
        );
    }
}
