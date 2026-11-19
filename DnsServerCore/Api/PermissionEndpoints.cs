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

internal sealed record UserGrant(string Username, bool View, bool Modify, bool Delete);

internal sealed record GroupGrant(string Name, bool View, bool Modify, bool Delete);

internal sealed record GrantsResponse(string Section, IReadOnlyList<UserGrant> Users, IReadOnlyList<GroupGrant> Groups);

internal sealed record UserGrantRequest(string? Username, bool View, bool Modify, bool Delete);

internal sealed record GroupGrantRequest(string? Name, bool View, bool Modify, bool Delete);

internal sealed record GrantsRequest(IReadOnlyList<UserGrantRequest>? Users, IReadOnlyList<GroupGrantRequest>? Groups);

/// <summary>
/// Grants per section under /api/v1/permissions, in the administration section, and grants per zone under
/// /api/v1/zones/{name}/permissions, in the zones section with a check on the zone itself. Only a console session
/// may change either.
/// </summary>
internal sealed class PermissionEndpoints
{
    private readonly IApiHost _host;

    private PermissionEndpoints(IApiHost host)
    {
        _host = host;
    }

    public static void Map(RouteGroupBuilder api, IApiHost host)
    {
        PermissionEndpoints endpoints = new(host);

        RouteGroupBuilder sections = api.MapGroup("/permissions").RequireSection(PermissionSection.Administration);
        sections.MapGet("", endpoints.List);
        sections.MapPut("/{section}", endpoints.ReplaceSectionAsync)
            .RequirePermission(PermissionSection.Administration, PermissionFlag.Delete)
            .RequireConsoleSession();

        RouteGroupBuilder zone = api.MapGroup("/zones/{name}/permissions")
            .RequirePermission(PermissionSection.Zones, PermissionFlag.Modify);
        zone.MapGet("", endpoints.GetZone);
        zone.MapPut("", endpoints.ReplaceZoneAsync).RequireConsoleSession();
    }

    private IResult List()
    {
        AuthManager authManager = _host.AuthManager;
        List<GrantsResponse> items = new(ApiSections.All.Length);

        foreach (PermissionSection section in ApiSections.All)
            items.Add(Describe(section, authManager.GetPermission(section)));

        return ApiJson.Ok(new ItemsResponse<GrantsResponse>(items));
    }

    private async Task<IResult> ReplaceSectionAsync(
        HttpContext context,
        string section,
        CancellationToken cancellationToken
    )
    {
        if (!ApiSections.TryParse(section, out PermissionSection parsed))
            return ApiProblem.NotFound();

        return await ReplaceAsync(context, parsed, null, cancellationToken);
    }

    /// <summary>A zone's grants. Needs zones: modify and view on the zone.</summary>
    private IResult GetZone(HttpContext context, string name)
    {
        string zone = ZoneName(name);
        UserSession caller = ApiCaller.Require(context);
        AuthManager authManager = _host.AuthManager;

        if (!authManager.IsPermitted(PermissionSection.Zones, zone, caller.User, PermissionFlag.View))
            return ApiProblem.Forbidden(PermissionSection.Zones, PermissionFlag.View, zone);

        return ApiJson.Ok(Describe(PermissionSection.Zones, authManager.GetPermission(PermissionSection.Zones, zone)));
    }

    /// <summary>Replaces a zone's grants. Needs zones: modify and delete on the zone.</summary>
    private async Task<IResult> ReplaceZoneAsync(HttpContext context, string name, CancellationToken cancellationToken)
    {
        string zone = ZoneName(name);
        UserSession caller = ApiCaller.Require(context);

        if (!_host.AuthManager.IsPermitted(PermissionSection.Zones, zone, caller.User, PermissionFlag.Delete))
            return ApiProblem.Forbidden(PermissionSection.Zones, PermissionFlag.Delete, zone);

        return await ReplaceAsync(context, PermissionSection.Zones, zone, cancellationToken);
    }

    private async Task<IResult> ReplaceAsync(
        HttpContext context,
        PermissionSection section,
        string? zone,
        CancellationToken cancellationToken
    )
    {
        UserSession caller = ApiCaller.Require(context);
        GrantsRequest body = await ApiJson.ReadBodyAsync<GrantsRequest>(context.Request, cancellationToken);
        AuthManager authManager = _host.AuthManager;

        Dictionary<string, string[]> errors = new(StringComparer.Ordinal);
        Dictionary<User, PermissionFlag> users = [];
        Dictionary<Group, PermissionFlag> groups = [];
        List<string> problems = [];

        if (body.Users is null)
            errors["users"] = ["List the user grants, or send an empty list."];

        foreach (UserGrantRequest? grant in body.Users ?? [])
        {
            if ((grant?.Username is not string username) || !User.IsUsernameValid(username)
                || (authManager.GetUser(username) is not User user))
            {
                problems.Add("No user is named '" + grant?.Username + "'.");
                continue;
            }

            PermissionFlag flags = ApiSections.ToFlags(new SectionFlags(grant.View, grant.Modify, grant.Delete));
            if (flags != PermissionFlag.None)
                users[user] = flags;
        }

        if (problems.Count > 0)
            errors["users"] = [.. problems];

        problems.Clear();

        if (body.Groups is null)
            errors["groups"] = ["List the group grants, or send an empty list."];

        foreach (GroupGrantRequest? grant in body.Groups ?? [])
        {
            if ((grant?.Name is not string groupName) || (groupName.Length is 0 or > 255)
                || (authManager.GetGroup(groupName) is not Group group))
            {
                problems.Add("No group is named '" + grant?.Name + "'.");
                continue;
            }

            PermissionFlag flags = ApiSections.ToFlags(new SectionFlags(grant.View, grant.Modify, grant.Delete));
            if (flags != PermissionFlag.None)
                groups[group] = flags;
        }

        if (problems.Count > 0)
            errors["groups"] = [.. problems];

        if (errors.Count > 0)
            return ApiProblem.ValidationFailed(errors);

        if (authManager.ReplaceGrants(section, zone, users, groups) is not Permission grants)
            return ApiProblem.NotFound();

        authManager.SaveConfigFile();
        _host.Log.Write(
            _host.GetClientEndPoint(context),
            "[" + caller.User.Username + "] Permissions were updated for section: " + ApiSections.NameOf(section)
            + (zone is null ? "" : "/" + zone)
        );

        return ApiJson.Ok(Describe(section, grants));
    }

    /// <summary>Zones are stored lowercase, without the trailing dot.</summary>
    private static string ZoneName(string name) => name.TrimEnd('.').ToLowerInvariant();

    private static GrantsResponse Describe(PermissionSection section, Permission? grants)
    {
        List<UserGrant> users = grants is null
            ? []
            : [.. grants.UserPermissions
                .Where(static entry => entry.Value != PermissionFlag.None)
                .OrderBy(static entry => entry.Key.Username, StringComparer.Ordinal)
                .Select(static entry =>
                {
                    SectionFlags flags = ApiSections.FlagsOf(entry.Value);
                    return new UserGrant(entry.Key.Username, flags.View, flags.Modify, flags.Delete);
                })];

        List<GroupGrant> groups = grants is null
            ? []
            : [.. grants.GroupPermissions
                .Where(static entry => entry.Value != PermissionFlag.None)
                .OrderBy(static entry => entry.Key.Name, StringComparer.OrdinalIgnoreCase)
                .Select(static entry =>
                {
                    SectionFlags flags = ApiSections.FlagsOf(entry.Value);
                    return new GroupGrant(entry.Key.Name, flags.View, flags.Modify, flags.Delete);
                })];

        return new GrantsResponse(ApiSections.NameOf(section), users, groups);
    }
}
