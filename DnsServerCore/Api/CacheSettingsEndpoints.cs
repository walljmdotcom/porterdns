#nullable enable

using System.Threading;
using System.Threading.Tasks;
using DnsServerCore.Dns;
using DnsServerCore.Dns.ZoneManagers;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace DnsServerCore.Api;

/// <param name="MaxEntries">0 means no limit.</param>
/// <param name="ServeStaleMaxSeconds">How long past its expiry an answer may still be served.</param>
internal sealed record CacheSettingsResponse(
    long MaxEntries,
    uint MinimumTtl,
    uint MaximumTtl,
    uint NegativeTtl,
    bool ServeStale,
    uint ServeStaleMaxSeconds,
    bool Prefetch
);

internal sealed record CacheSettingsRequest(
    long? MaxEntries,
    long? MinimumTtl,
    long? MaximumTtl,
    long? NegativeTtl,
    bool? ServeStale,
    long? ServeStaleMaxSeconds,
    bool? Prefetch
);

/// <summary>/api/v1/settings/cache: how many answers the cache keeps, how long, and when it serves them stale.</summary>
internal sealed class CacheSettingsEndpoints
{
    /// <summary>The engine's cap on serving an expired answer: 7 days.</summary>
    private const long MaxServeStaleSeconds = 7 * 24 * 60 * 60;

    private readonly SettingsStore _store;

    private CacheSettingsEndpoints(SettingsStore store)
    {
        _store = store;
    }

    public static void Map(RouteGroupBuilder settings, SettingsStore store)
    {
        CacheSettingsEndpoints endpoints = new(store);
        settings.MapGet("/cache", endpoints.Get);
        settings.MapPut("/cache", endpoints.ReplaceAsync);
    }

    private IResult Get() => ApiJson.Ok(Describe(_store.Server));

    private async Task<IResult> ReplaceAsync(HttpContext context, CancellationToken cancellationToken)
    {
        CacheSettingsRequest body = await ApiJson.ReadBodyAsync<CacheSettingsRequest>(
            context.Request,
            cancellationToken
        );

        await _store.Gate.WaitAsync(cancellationToken);
        try
        {
            FieldErrors errors = new();
            long maxEntries = errors.Number(body.MaxEntries, "maxEntries", 0, long.MaxValue);
            uint minimumTtl = errors.Ttl(body.MinimumTtl, "minimumTtl");
            uint maximumTtl = errors.Ttl(body.MaximumTtl, "maximumTtl");
            uint negativeTtl = errors.Ttl(body.NegativeTtl, "negativeTtl");
            bool serveStale = errors.Flag(body.ServeStale, "serveStale");
            long serveStaleMaxSeconds = errors.Number(
                body.ServeStaleMaxSeconds,
                "serveStaleMaxSeconds",
                0,
                MaxServeStaleSeconds
            );
            bool prefetch = errors.Flag(body.Prefetch, "prefetch");

            if (!errors.Has("minimumTtl") && !errors.Has("maximumTtl") && (minimumTtl > maximumTtl))
                errors.Add("maximumTtl", "Must be at least the shortest time.");

            if (errors.Any)
                return errors.ToProblem();

            DnsServer server = _store.Server;
            CacheZoneManager cache = server.CacheZoneManager;
            cache.MaximumEntries = maxEntries;
            cache.MinimumRecordTtl = minimumTtl;
            cache.MaximumRecordTtl = maximumTtl;
            cache.NegativeRecordTtl = negativeTtl;
            cache.ServeStaleTtl = (uint)serveStaleMaxSeconds;
            server.ServeStale = serveStale;
            server.EnableCachePrefetch = prefetch;

            await _store.SavedAsync(context, "Cache");
            return ApiJson.Ok(Describe(server));
        }
        finally
        {
            _store.Gate.Release();
        }
    }

    private static CacheSettingsResponse Describe(DnsServer server)
    {
        CacheZoneManager cache = server.CacheZoneManager;
        return new CacheSettingsResponse(
            cache.MaximumEntries,
            cache.MinimumRecordTtl,
            cache.MaximumRecordTtl,
            cache.NegativeRecordTtl,
            server.ServeStale,
            cache.ServeStaleTtl,
            server.EnableCachePrefetch
        );
    }
}
