#nullable enable

using DnsServerCore.Auth;
using DnsServerCore.Dns.Zones;
using Microsoft.AspNetCore.Http;

namespace DnsServerCore.Api;

/// <summary>
/// Finds the zone an /api/v1 path names and checks the caller's grant on it. A token carries no per-zone grants,
/// so the grant checked is its maker's. A zone that doesn't exist answers as one the caller has no grant on, so a
/// zone's name doesn't leak to someone who can't see it.
/// </summary>
internal static class ZoneAccess
{
    /// <summary>
    /// A zone name from a path as the engine stores it: punycode, lowercase, without the trailing dot. Text that
    /// isn't a domain name is only trimmed and lowercased, so it names no zone.
    /// </summary>
    public static string NameFromPath(string name) =>
        ApiDomainName.TryNormalize(name, out string normalized) ? normalized : name.TrimEnd('.').ToLowerInvariant();

    /// <summary>Whether the caller's user holds <paramref name="flag"/> on the zone.</summary>
    public static bool IsPermitted(IApiHost host, HttpContext context, string zoneName, PermissionFlag flag) =>
        host.AuthManager.IsPermitted(PermissionSection.Zones, zoneName, ApiCaller.Require(context).User, flag);

    /// <summary>The zone the path names, once the caller's user holds <paramref name="flag"/> on it.</summary>
    /// <exception cref="ApiProblemException">403 without the grant, or 404 when the zone is gone.</exception>
    public static AuthZoneInfo Require(IApiHost host, HttpContext context, string pathName, PermissionFlag flag)
    {
        string name = NameFromPath(pathName);

        if (!IsPermitted(host, context, name, flag))
            throw new ApiProblemException(ApiProblem.Forbidden(PermissionSection.Zones, flag, name));

        return host.DnsServer.AuthZoneManager.GetAuthZoneInfo(name)
            ?? throw new ApiProblemException(ApiProblem.NotFound());
    }
}
