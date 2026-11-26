#nullable enable

using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;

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

    private SaveChangesFilter(IApiHost host, bool scopes)
    {
        _host = host;
        _scopes = scopes;
    }

    /// <summary>The filter for the zones group, which saves zones.</summary>
    public static SaveChangesFilter ForZones(IApiHost host) => new(host, scopes: false);

    /// <summary>The filter for the DHCP group, which saves scopes, and zones for the DNS records of leases.</summary>
    public static SaveChangesFilter ForDhcp(IApiHost host) => new(host, scopes: true);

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
