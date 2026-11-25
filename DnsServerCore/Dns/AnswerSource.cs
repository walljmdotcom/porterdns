#nullable enable

using System.Threading.Tasks;
using DnsServerCore.Dns.ZoneManagers;
using TechnitiumLibrary.Net.Dns;

namespace DnsServerCore.Dns;

/// <summary>
/// Where an answer came from: the forwarder that gave it, or <see cref="RootServers"/> when this server resolved the
/// name itself. A response carries it as its metadata's name server, and a cached record keeps its response's
/// metadata, so a cache hit names the source of the answer that filled the cache.
/// </summary>
internal static class AnswerSource
{
    /// <summary>
    /// Stands for the root servers. A name under .invalid can't be a real forwarder's, and the cache file keeps a name
    /// server as its protocol and text, so this reads back equal to itself.
    /// </summary>
    public static readonly NameServerAddress RootServers =
        NameServerAddress.Parse("root-servers.invalid", DnsTransportProtocol.Udp);

    /// <summary>The one metadata every record learned from the root servers shares.</summary>
    public static readonly DnsDatagramMetadata RootServersMetadata = new(RootServers, 0, 0);

    /// <summary>What the query log stores for an answer from the root servers: the root zone's name.</summary>
    public const string RootServersVia = ".";

    /// <summary>The query log's text for where an answer came from, or null when nothing names a server.</summary>
    public static string? ViaOf(DnsDatagramMetadata? metadata) =>
        metadata?.NameServer switch
        {
            null => null,
            NameServerAddress server when server.Equals(RootServers) => RootServersVia,
            NameServerAddress server => server.OriginalAddress,
        };
}

/// <summary>
/// The resolver's cache as a resolution from the root servers uses it: reads go to the cache it wraps, and what the
/// resolution caches is recorded as coming from the root servers rather than from each name server it asked.
/// </summary>
internal sealed class RootServersDnsCache : IDnsCache
{
    private readonly IDnsCache _cache;

    public RootServersDnsCache(IDnsCache cache)
    {
        _cache = cache;
    }

    public Task<DnsDatagram> QueryAsync(
        DnsDatagram request,
        bool serveStale = false,
        bool findClosestNameServers = false,
        bool resetExpiry = false
    ) => _cache.QueryAsync(request, serveStale, findClosestNameServers, resetExpiry);

    public void CacheResponse(DnsDatagram response, bool isDnssecBadCache = false, string? zoneCut = null)
    {
        bool outer = CacheZoneManager.CachingRootServersAnswer;
        CacheZoneManager.CachingRootServersAnswer = true;
        try
        {
            _cache.CacheResponse(response, isDnssecBadCache, zoneCut);
        }
        finally
        {
            CacheZoneManager.CachingRootServersAnswer = outer;
        }
    }
}
