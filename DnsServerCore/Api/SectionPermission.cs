#nullable enable

using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using DnsServerCore.Auth;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace DnsServerCore.Api;

/// <summary>
/// The section an endpoint belongs to, and the flag it needs there. A null flag follows the method: view for GET,
/// modify for POST, PUT, and PATCH, delete for DELETE. Metadata on an endpoint overrides its group's.
/// </summary>
internal sealed record SectionPermission(PermissionSection Section, PermissionFlag? Flag);

/// <summary>
/// Marks an endpoint any signed-in caller may reach, because its handler limits it to what the caller owns or may
/// see. Every /api/v1 endpoint carries this, a <see cref="SectionPermission"/>, or AllowAnonymous.
/// </summary>
internal sealed record AnySignedInCaller;

internal static class SectionPermissionExtensions
{
    /// <summary>Lets any signed-in caller reach the endpoint. Its handler must check what the caller may do.</summary>
    public static TBuilder AllowAnySignedInCaller<TBuilder>(this TBuilder builder)
        where TBuilder : IEndpointConventionBuilder => builder.WithMetadata(new AnySignedInCaller());

    /// <summary>Requires the flag the HTTP method implies on <paramref name="section"/>.</summary>
    public static TBuilder RequireSection<TBuilder>(this TBuilder builder, PermissionSection section)
        where TBuilder : IEndpointConventionBuilder
    {
        _ = ApiSections.NameOf(section);
        return builder.WithMetadata(new SectionPermission(section, null));
    }

    /// <summary>Requires <paramref name="flag"/> on <paramref name="section"/> whatever the HTTP method.</summary>
    public static TBuilder RequirePermission<TBuilder>(
        this TBuilder builder,
        PermissionSection section,
        PermissionFlag flag
    )
        where TBuilder : IEndpointConventionBuilder
    {
        _ = ApiSections.NameOf(section);
        _ = ApiSections.NameOf(flag);
        return builder.WithMetadata(new SectionPermission(section, flag));
    }
}

/// <summary>The engine's permission sections and flags under their /api/v1 names.</summary>
internal static class ApiSections
{
    /// <summary>The sections /api/v1 exposes, in the order /me lists them.</summary>
    public static ReadOnlySpan<PermissionSection> All =>
        [
            PermissionSection.Administration,
            PermissionSection.Blocking,
            PermissionSection.Cache,
            PermissionSection.Dashboard,
            PermissionSection.Devices,
            PermissionSection.DhcpServer,
            PermissionSection.DnsClient,
            PermissionSection.Logs,
            PermissionSection.Settings,
            PermissionSection.Zones,
        ];

    /// <exception cref="ArgumentOutOfRangeException">The section has no /api/v1 name.</exception>
    public static string NameOf(PermissionSection section) =>
        section switch
        {
            PermissionSection.Administration => "administration",
            PermissionSection.Blocking => "blocking",
            PermissionSection.Cache => "cache",
            PermissionSection.Dashboard => "dashboard",
            PermissionSection.Devices => "devices",
            PermissionSection.DhcpServer => "dhcp",
            PermissionSection.DnsClient => "dnsClient",
            PermissionSection.Logs => "logs",
            PermissionSection.Settings => "settings",
            PermissionSection.Zones => "zones",
            _ => throw new ArgumentOutOfRangeException(nameof(section), section, "Not an /api/v1 section."),
        };

    /// <summary>The section an /api/v1 name stands for, matched exactly.</summary>
    public static bool TryParse(string name, out PermissionSection section)
    {
        foreach (PermissionSection candidate in All)
        {
            if (string.Equals(NameOf(candidate), name, StringComparison.Ordinal))
            {
                section = candidate;
                return true;
            }
        }

        section = PermissionSection.Unknown;
        return false;
    }

    /// <summary>Every section's flags, in the shape /me and tokens write them.</summary>
    public static Dictionary<string, SectionFlags> Map(Func<PermissionSection, PermissionFlag, bool> holds)
    {
        Dictionary<string, SectionFlags> permissions = new(All.Length, StringComparer.Ordinal);

        foreach (PermissionSection section in All)
        {
            permissions[NameOf(section)] = new SectionFlags(
                holds(section, PermissionFlag.View),
                holds(section, PermissionFlag.Modify),
                holds(section, PermissionFlag.Delete)
            );
        }

        return permissions;
    }

    /// <summary>The three flags as the /me shape writes them.</summary>
    public static SectionFlags FlagsOf(PermissionFlag flags) =>
        new(
            flags.HasFlag(PermissionFlag.View),
            flags.HasFlag(PermissionFlag.Modify),
            flags.HasFlag(PermissionFlag.Delete)
        );

    public static PermissionFlag ToFlags(SectionFlags flags) =>
        (flags.View ? PermissionFlag.View : PermissionFlag.None)
        | (flags.Modify ? PermissionFlag.Modify : PermissionFlag.None)
        | (flags.Delete ? PermissionFlag.Delete : PermissionFlag.None);

    /// <exception cref="ArgumentOutOfRangeException">Not exactly one of view, modify, and delete.</exception>
    public static string NameOf(PermissionFlag flag) =>
        flag switch
        {
            PermissionFlag.View => "view",
            PermissionFlag.Modify => "modify",
            PermissionFlag.Delete => "delete",
            _ => throw new ArgumentOutOfRangeException(nameof(flag), flag, "Not a single permission flag."),
        };

    public static PermissionFlag FlagFor(string method)
    {
        if (HttpMethods.IsGet(method) || HttpMethods.IsHead(method))
            return PermissionFlag.View;

        if (HttpMethods.IsDelete(method))
            return PermissionFlag.Delete;

        return PermissionFlag.Modify;
    }
}

/// <summary>Refuses a request whose user lacks the flag the endpoint's <see cref="SectionPermission"/> names.</summary>
internal sealed class SectionPermissionFilter : IEndpointFilter
{
    private readonly AuthManager _authManager;

    public SectionPermissionFilter(AuthManager authManager)
    {
        _authManager = authManager;
    }

    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        HttpContext httpContext = context.HttpContext;
        SectionPermission? required = httpContext.GetEndpoint()?.Metadata.GetMetadata<SectionPermission>();

        if (required is not null)
        {
            PermissionFlag flag = required.Flag ?? ApiSections.FlagFor(httpContext.Request.Method);
            UserSession? caller = ApiCaller.Current(httpContext);

            if ((caller is null) || !_authManager.IsPermitted(required.Section, caller, flag))
                return ApiProblem.Forbidden(required.Section, flag);
        }

        return await next(context);
    }
}
