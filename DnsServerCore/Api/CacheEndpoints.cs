#nullable enable

using System;
using System.Buffers;
using System.Buffers.Text;
using System.Collections.Generic;
using System.Text;
using DnsServerCore.Auth;
using DnsServerCore.Dns.ZoneManagers;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using TechnitiumLibrary.Net.Dns;
using TechnitiumLibrary.Net.Dns.ResourceRecords;

namespace DnsServerCore.Api;

/// <param name="Data">The record data in zone-file form; null for a cached negative answer.</param>
/// <param name="Negative">A cached negative or failed answer rather than a record.</param>
/// <param name="Rcode">The answer code a negative entry gives back; null for a record.</param>
/// <param name="Stale">Past its TTL and kept only to serve stale answers.</param>
internal sealed record CacheRecordResponse(
    string Type,
    uint TtlRemaining,
    string? Data,
    bool Negative,
    string? Rcode,
    bool Stale
);

/// <param name="RecordCount">Entries cached at the child name itself, not below it.</param>
internal sealed record CacheChildResponse(string Name, int RecordCount);

/// <param name="TotalEntries">Entries in the whole cache.</param>
internal sealed record CachePageResponse(
    string Name,
    long TotalEntries,
    IReadOnlyList<CacheRecordResponse> Records,
    IReadOnlyList<CacheChildResponse> Children,
    string? NextCursor
);

internal sealed record CacheFlushResponse(long Removed);

/// <summary>
/// The resolver's cache under /api/v1/cache, in the cache section: browsed one name at a time, with the names below
/// it paged by label, and cleared by name or all at once.
/// </summary>
internal sealed class CacheEndpoints
{
    private readonly IApiHost _host;

    private CacheEndpoints(IApiHost host)
    {
        _host = host;
    }

    public static void Map(RouteGroupBuilder api, IApiHost host)
    {
        CacheEndpoints endpoints = new(host);
        RouteGroupBuilder cache = api.MapGroup("/cache").RequireSection(PermissionSection.Cache);

        cache.MapGet("", endpoints.Browse);
        cache.MapDelete("", endpoints.Delete);
        cache.MapPost("/flush", endpoints.Flush).RequirePermission(PermissionSection.Cache, PermissionFlag.Delete);
    }

    private CacheZoneManager Cache => _host.DnsServer.CacheZoneManager;

    /// <summary>
    /// What's cached at a name, and a page of the names directly below it in label order. The cursor is the last
    /// label of the page before.
    /// </summary>
    private IResult Browse(HttpContext context)
    {
        IQueryCollection query = context.Request.Query;
        int limit = ApiQuery.Limit(query);

        string after = "";
        if (ApiQuery.Single(query, "cursor") is string cursor)
        {
            if (!TryDecodeCursor(cursor, out after))
                return ApiProblem.BadRequest("The cursor isn't one this endpoint gave out.");
        }

        if (!ApiDomainName.TryNormalize(ApiQuery.Single(query, "name") ?? "", out string name))
            return NameInvalid("Not a domain name.");

        List<DnsResourceRecord> found = [];
        Cache.ListAllRecords(name, found);
        List<CacheRecordResponse> records = new(found.Count);
        found.Sort(static (x, y) => x.Type != y.Type ? x.Type.CompareTo(y.Type) : x.TTL.CompareTo(y.TTL));
        foreach (DnsResourceRecord record in found)
            records.Add(RecordOf(record));

        List<string> labels = [];
        Cache.ListSubDomains(name, labels);
        labels.Sort(StringComparer.Ordinal);

        List<CacheChildResponse> children = new(Math.Min(limit, labels.Count));
        string? next = null;
        string? previous = null;
        foreach (string label in labels)
        {
            if ((string.CompareOrdinal(label, after) <= 0) || (label == previous))
                continue;

            if (children.Count == limit)
            {
                next = EncodeCursor(previous ?? label);
                break;
            }

            string child = name.Length == 0 ? label : label + "." + name;
            found.Clear();
            Cache.ListAllRecords(child, found);
            children.Add(new CacheChildResponse(child, found.Count));
            previous = label;
        }

        return ApiJson.Ok(new CachePageResponse(name, Cache.TotalEntries, records, children, next));
    }

    /// <summary>Removes a name and everything cached below it.</summary>
    private IResult Delete(HttpContext context)
    {
        UserSession caller = ApiCaller.Require(context);
        string text = ApiQuery.Single(context.Request.Query, "name") ?? "";

        if (!ApiDomainName.TryNormalize(text, out string name))
            return NameInvalid("Not a domain name.");

        if (name.Length == 0)
            return NameInvalid("Name the part of the cache to remove. To empty all of it, flush the cache.");

        if (!DeleteTree(name))
            return ApiProblem.NotFound();

        _host.Log.Write(
            _host.GetClientEndPoint(context),
            "[" + caller.User.Username + "] Cached zone was deleted: " + name
        );

        return TypedResults.NoContent();
    }

    /// <summary>Empties the cache. The count is read just before, so a query landing between isn't in it.</summary>
    private IResult Flush(HttpContext context)
    {
        UserSession caller = ApiCaller.Require(context);
        long removed = Cache.TotalEntries;
        Cache.Flush();

        _host.Log.Write(_host.GetClientEndPoint(context), "[" + caller.User.Username + "] Cache was flushed.");
        return ApiJson.Ok(new CacheFlushResponse(removed));
    }

    /// <summary>
    /// Removes a name and the names below it. The engine's subtree removal is only used at a name with entries of its
    /// own: at a name without, it removes what lies below the nearest node of its key tree, which can be a sibling
    /// whose label starts the same way. Below a bare name, each child is removed in turn.
    /// </summary>
    /// <returns>Whether anything was removed.</returns>
    private bool DeleteTree(string name)
    {
        List<DnsResourceRecord> records = [];
        Cache.ListAllRecords(name, records);
        if (records.Count > 0)
            return Cache.DeleteZone(name);

        List<string> labels = [];
        Cache.ListSubDomains(name, labels);

        bool removed = false;
        foreach (string label in labels)
            removed |= DeleteTree(label + "." + name);

        return removed;
    }

    private static CacheRecordResponse RecordOf(DnsResourceRecord record)
    {
        if (record.RDATA is DnsCache.DnsSpecialCacheRecordData negative)
        {
            return new CacheRecordResponse(
                ApiDns.TypeName(record.Type),
                record.TTL,
                null,
                true,
                ApiDns.RcodeName(negative.RCODE),
                record.IsStale
            );
        }

        return new CacheRecordResponse(
            ApiDns.TypeName(record.Type),
            record.TTL,
            ApiDns.DataText(record.RDATA),
            false,
            null,
            record.IsStale
        );
    }

    private static ApiProblem NameInvalid(string message) =>
        ApiProblem.ValidationFailed(new Dictionary<string, string[]> { ["name"] = [message] });

    private static string EncodeCursor(string label) => Base64Url.EncodeToString(Encoding.UTF8.GetBytes(label));

    private static bool TryDecodeCursor(string cursor, out string label)
    {
        label = "";
        if ((cursor.Length == 0) || (cursor.Length > 128))
            return false;

        Span<byte> bytes = stackalloc byte[96];
        OperationStatus status = Base64Url.DecodeFromChars(cursor, bytes, out _, out int written);
        if ((status != OperationStatus.Done) || (written == 0) || (written > 63))
            return false;

        label = Encoding.UTF8.GetString(bytes[..written]);
        return true;
    }
}
