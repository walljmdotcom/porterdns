#nullable enable

using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace DnsServerCore.Api;

/// <summary>
/// Writes what a request changed to porter.db before the reply goes out, so no handler saves for itself. After any
/// request but GET or HEAD it writes every zone waiting to be saved, and on the DHCP group every scope as well. It
/// writes even when the handler threw, since whatever the handler changed before then is already in memory.
/// </summary>
internal sealed class SaveChangesFilter : IEndpointFilter
{
    private readonly IApiHost _host;
    private readonly bool _scopes;

    public SaveChangesFilter(IApiHost host, bool scopes)
    {
        _host = host;
        _scopes = scopes;
    }

    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        string method = context.HttpContext.Request.Method;
        if (HttpMethods.IsGet(method) || HttpMethods.IsHead(method))
            return await next(context);

        try
        {
            return await next(context);
        }
        finally
        {
            if (_scopes)
                await _host.Dhcp.SaveAllScopesAsync();

            await _host.DnsServer.AuthZoneManager.SavePendingZonesAsync();
        }
    }
}

/// <summary>Marks an endpoint whose group runs <see cref="SaveChangesFilter"/>, which a test checks for.</summary>
internal sealed record SavesChanges;

internal static class SaveChangesExtensions
{
    /// <summary>Saves the zones a request under the group changed before it answers.</summary>
    public static RouteGroupBuilder SavesZoneChanges(this RouteGroupBuilder group, IApiHost host) =>
        Add(group, new SaveChangesFilter(host, scopes: false));

    /// <summary>Saves the scopes, and the zones that hold their leases' records, before a request answers.</summary>
    public static RouteGroupBuilder SavesDhcpChanges(this RouteGroupBuilder group, IApiHost host) =>
        Add(group, new SaveChangesFilter(host, scopes: true));

    private static RouteGroupBuilder Add(RouteGroupBuilder group, SaveChangesFilter filter)
    {
        group.AddEndpointFilter(filter);
        return group.WithMetadata(new SavesChanges());
    }
}
