#nullable enable

using System;
using System.Buffers.Text;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using DnsServerCore.Auth;
using DnsServerCore.Blocking;
using DnsServerCore.Dns;
using DnsServerCore.History;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using TechnitiumLibrary.Net.Dns;
using TechnitiumLibrary.Net.Dns.ResourceRecords;

namespace DnsServerCore.Api;

/// <param name="Name">Null for a device the server has since forgotten, or one with no name.</param>
internal sealed record QueryDeviceResponse(string Id, string? Name);

internal sealed record QueryAnswerResponse(string Type, long Ttl, string Data);

/// <summary>What blocked a query.</summary>
/// <param name="ListName">Null when the list has since been removed.</param>
/// <param name="Rule">The rule's value, or the line of the list that matched.</param>
/// <param name="Scope">Who the rule applies to; null for a list, and for a rule since removed.</param>
internal sealed record QueryBlockedResponse(
    BlockedBy Source,
    long? ListId,
    string? ListName,
    long? RuleId,
    string? Rule,
    BlockingRuleScope? Scope
);

/// <summary>Where a resolved or cached answer came from.</summary>
internal enum QueryViaSource
{
    /// <summary>A forwarder: one of the server's, a forwarding rule's, or a forwarder zone's.</summary>
    Forwarder,

    /// <summary>The server resolved the name itself, from the root servers.</summary>
    Root,
}

/// <param name="Forwarder">The forwarder's address as configured; null for the root servers.</param>
internal sealed record QueryViaResponse(QueryViaSource Source, string? Forwarder)
{
    /// <summary>The response for a stored row's via, or null when the row has none.</summary>
    public static QueryViaResponse? Of(string? via) =>
        via switch
        {
            null => null,
            AnswerSource.RootServersVia => new QueryViaResponse(QueryViaSource.Root, null),
            _ => new QueryViaResponse(QueryViaSource.Forwarder, via),
        };
}

/// <param name="Device">Null when the client isn't a known device, or history hides addresses.</param>
/// <param name="ClientAddress">Null when history hides addresses.</param>
/// <param name="Rcode">The response code in lowerCamel; null for a dropped query, which got no response.</param>
/// <param name="Answer">The first records of the answer.</param>
/// <param name="Blocked">Set for a blocked query whose cause Porter knows.</param>
/// <param name="Via">Set for a resolved or cached query whose answer's source is known.</param>
/// <param name="Zone">Set for a query answered from a zone this server holds.</param>
internal sealed record QueryResponse(
    long Id,
    DateTime At,
    QueryDeviceResponse? Device,
    string? ClientAddress,
    string Name,
    string Type,
    QueryResult Result,
    string? Rcode,
    string Protocol,
    double DurationMs,
    IReadOnlyList<QueryAnswerResponse> Answer,
    QueryBlockedResponse? Blocked,
    QueryViaResponse? Via,
    string? Zone
);

internal sealed record QueryPageResponse(IReadOnlyList<QueryResponse> Items, string? NextCursor);

internal sealed record QueryResultCounts(long Blocked, long Resolved, long Cached, long Local, long Dropped);

internal sealed record QueryCountsResponse(long Total, QueryResultCounts ByResult);

/// <summary>One name among the queries a filter matches.</summary>
/// <param name="Queries">How many of the matching queries asked for the name.</param>
/// <param name="Devices">
/// How many clients asked: a known device counts once by its id, and any other client once per address, or per hashed
/// address while history hides addresses.
/// </param>
/// <param name="Blocked">What blocked the most recent blocked query among them; null when none was blocked.</param>
internal sealed record QueryDomainResponse(
    string Name,
    long Queries,
    long Devices,
    DateTime FirstAt,
    DateTime LastAt,
    QueryResultCounts ByResult,
    QueryBlockedResponse? Blocked
);

internal sealed record QueryDomainPageResponse(IReadOnlyList<QueryDomainResponse> Items, string? NextCursor);

/// <summary>
/// Turns stored query rows into what the API answers, looking up the names that rows hold only ids for. One is made
/// per request, or per stream, since the names can change.
/// </summary>
internal sealed class QueryDescriber
{
    private readonly IApiHost _host;
    private readonly Dictionary<long, string> _lists;
    private readonly Dictionary<long, BlockingRuleView> _rules;
    private readonly Dictionary<long, string> _groups;

    public QueryDescriber(IApiHost host)
    {
        _host = host;
        _lists = host.Blocking.Lists().ToDictionary(static list => list.Id, static list => list.Name);
        _rules = host.Blocking.Rules().ToDictionary(static rule => rule.Id);
        _groups = host.Blocking.Groups().ToDictionary(static group => group.Id, static group => group.Name);
    }

    public QueryResponse Describe(QueryRow row)
    {
        QueryResult result = (QueryResult)row.Result;

        return new QueryResponse(
            row.Id,
            row.At.UtcDateTime,
            Device(row.DeviceId),
            row.Client,
            row.Name,
            ApiDns.TypeName((DnsResourceRecordType)row.Type),
            result,
            row.Rcode is long rcode ? ApiDns.RcodeName((DnsResponseCode)rcode) : null,
            ProtocolName((DnsTransportProtocol)row.Protocol),
            row.DurationUs / 1000.0,
            Answer(row.Answer),
            Blocked((BlockedBy?)row.BlockedSource, row.BlockedListId, row.BlockedRuleId, row.BlockedRule),
            QueryViaResponse.Of(row.Via),
            result == QueryResult.Local ? Zone(row.Name) : null
        );
    }

    /// <summary>
    /// The zone holding a name, or null. A logged name is whatever the client sent, and the zone lookup throws on one
    /// that isn't a valid domain name, which no zone can hold anyway.
    /// </summary>
    private string? Zone(string name) =>
        DnsClient.IsDomainNameValid(name) ? _host.DnsServer.AuthZoneManager.FindAuthZoneInfo(name)?.Name : null;

    public QueryDomainResponse Describe(QueryDomainRow row) =>
        new(
            row.Name,
            row.Queries ?? 0,
            row.Devices ?? 0,
            DateTimeOffset.FromUnixTimeMilliseconds(row.FirstAt ?? 0).UtcDateTime,
            DateTimeOffset.FromUnixTimeMilliseconds(row.LastAt ?? 0).UtcDateTime,
            new QueryResultCounts(
                row.Blocked ?? 0,
                row.Resolved ?? 0,
                row.Cached ?? 0,
                row.Local ?? 0,
                row.Dropped ?? 0
            ),
            Blocked((BlockedBy?)row.BlockedSource, row.BlockedListId, row.BlockedRuleId, row.BlockedRule)
        );

    public QueryDeviceResponse? Device(string? id) =>
        id is null ? null : new QueryDeviceResponse(id, _host.Devices.Get(id)?.Name);

    public QueryBlockedResponse? Blocked(BlockedBy? source, long? listId, long? ruleId, string? rule)
    {
        if (source is not BlockedBy by)
            return null;

        BlockingRuleScope? scope = null;
        if ((ruleId is long id) && _rules.TryGetValue(id, out BlockingRuleView? view))
        {
            scope =
                view.DeviceId is string device
                    ? new BlockingRuleScope(ApiScopeType.Device, device, _host.Devices.Get(device)?.Name)
                : view.GroupId is long group
                    ? new BlockingRuleScope(
                        ApiScopeType.Group,
                        group.ToString(CultureInfo.InvariantCulture),
                        _groups.GetValueOrDefault(group)
                    )
                : new BlockingRuleScope(ApiScopeType.Everyone, null, null);
        }

        return new QueryBlockedResponse(
            by,
            listId,
            listId is long list ? _lists.GetValueOrDefault(list) : null,
            ruleId,
            rule,
            scope
        );
    }

    public static string ProtocolName(DnsTransportProtocol protocol) =>
        JsonNamingPolicy.CamelCase.ConvertName(protocol.ToString());

    private static List<QueryAnswerResponse> Answer(string? json)
    {
        if (json is null)
            return [];

        try
        {
            return JsonSerializer.Deserialize(json, ApiJson.TypeInfo<List<QueryAnswerResponse>>()) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }
}

/// <summary>Reads the filters GET /queries, its counts and export, and the live stream share.</summary>
internal static class QueryFilters
{
    private static readonly (string Name, DnsTransportProtocol Protocol)[] Protocols =
    [
        ("udp", DnsTransportProtocol.Udp),
        ("tcp", DnsTransportProtocol.Tcp),
        ("tls", DnsTransportProtocol.Tls),
        ("https", DnsTransportProtocol.Https),
        ("quic", DnsTransportProtocol.Quic),
    ];

    /// <summary>The filter the query string asks for. A value that can't be read ends the request with a 400.
    /// </summary>
    public static QueryFilter Read(IQueryCollection query)
    {
        string? domain = null;
        if (ApiQuery.Single(query, "domain") is string name)
        {
            if (!ApiDomainName.TryNormalize(name, out string normalized))
                throw Bad("domain isn't a domain name.");

            domain = normalized;
        }

        QueryResult? result = null;
        if (ApiQuery.Single(query, "result") is string resultText)
        {
            result = resultText switch
            {
                "blocked" => QueryResult.Blocked,
                "resolved" => QueryResult.Resolved,
                "cached" => QueryResult.Cached,
                "local" => QueryResult.Local,
                "dropped" => QueryResult.Dropped,
                _ => throw Bad("result must be blocked, resolved, cached, local, or dropped."),
            };
        }

        int? type = null;
        if (ApiQuery.Single(query, "type") is string typeText)
        {
            if (!ApiDns.TryParseType(typeText, out DnsResourceRecordType parsed))
                throw Bad("type isn't a record type.");

            type = (int)parsed;
        }

        int? rcode = null;
        if (ApiQuery.Single(query, "rcode") is string rcodeText)
        {
            DnsResponseCode? code = null;
            foreach (DnsResponseCode candidate in Enum.GetValues<DnsResponseCode>())
            {
                if (ApiDns.RcodeName(candidate) == rcodeText)
                    code = candidate;
            }

            rcode = (int)(code ?? throw Bad("rcode isn't a response code, such as noError or nxDomain."));
        }

        int? protocol = null;
        if (ApiQuery.Single(query, "protocol") is string protocolText)
        {
            int index = Array.FindIndex(Protocols, entry => entry.Name == protocolText);
            if (index < 0)
                throw Bad("protocol must be udp, tcp, tls, https, or quic.");

            protocol = (int)Protocols[index].Protocol;
        }

        return new QueryFilter(
            Time(query, "from"),
            Time(query, "to"),
            ApiQuery.Single(query, "device"),
            domain,
            result,
            type,
            rcode,
            protocol
        );
    }

    /// <summary>An RFC 3339 time from the query string, or null when absent.</summary>
    public static DateTimeOffset? Time(IQueryCollection query, string name)
    {
        if (ApiQuery.Single(query, name) is not string text)
            return null;

        if (!DateTimeOffset.TryParse(
            text,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
            out DateTimeOffset time
        ))
        {
            throw Bad(name + " must be an RFC 3339 time.");
        }

        return time;
    }

    /// <summary>Whether a row just recorded passes a stream's filter, which has no time range.</summary>
    public static bool Matches(QueryFilter filter, QueryRow row) =>
        ((filter.DeviceId is null) || (filter.DeviceId == row.DeviceId))
        && ((filter.Result is null) || ((long)filter.Result == row.Result))
        && ((filter.Type is null) || (filter.Type == row.Type))
        && ((filter.Rcode is null) || (filter.Rcode == row.Rcode))
        && ((filter.Protocol is null) || (filter.Protocol == row.Protocol))
        && ((filter.Domain is not string domain) || IsAtOrUnder(row.Name, domain));

    private static bool IsAtOrUnder(string name, string domain) =>
        (domain.Length == 0)
        || name.Equals(domain, StringComparison.Ordinal)
        || (name.EndsWith(domain, StringComparison.Ordinal) && (name[name.Length - domain.Length - 1] == '.'));

    private static ApiProblemException Bad(string message) => new(ApiProblem.BadRequest(message));
}

/// <summary>
/// /api/v1/queries: the query log, newest first, its counts by result, the names it asked for, a CSV of either, and
/// deleting it. A page of queries is read by id, so it costs the same however far back it starts.
/// </summary>
internal sealed class QueryEndpoints
{
    private const int ExportPageSize = 1000;

    private readonly IApiHost _host;

    private QueryEndpoints(IApiHost host)
    {
        _host = host;
    }

    public static void Map(RouteGroupBuilder api, IApiHost host)
    {
        QueryEndpoints endpoints = new(host);
        RouteGroupBuilder queries = api.MapGroup("/queries").RequireSection(PermissionSection.Logs);

        queries.MapGet("", endpoints.ListAsync);
        queries.MapGet("/counts", endpoints.CountsAsync);
        queries.MapGet("/export", endpoints.ExportAsync);
        queries.MapGet("/domains", endpoints.DomainsAsync);
        queries.MapGet("/domains/export", endpoints.ExportDomainsAsync);
        queries.MapDelete("", endpoints.DeleteAsync);
    }

    private async Task<IResult> ListAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        int limit = ApiQuery.Limit(request.Query);
        long? before = null;
        if (ApiQuery.Single(request.Query, "cursor") is string cursor)
        {
            if (!long.TryParse(cursor, NumberStyles.None, CultureInfo.InvariantCulture, out long id))
                return ApiProblem.BadRequest("cursor isn't one this list gave.");

            before = id;
        }

        QueryFilter filter = QueryFilters.Read(request.Query);
        QueryPage page = await _host.History.PageAsync(filter, before, limit, cancellationToken);

        QueryDescriber describer = new(_host);
        return ApiJson.Ok(
            new QueryPageResponse(
                [.. page.Items.Select(describer.Describe)],
                page.NextBefore?.ToString(CultureInfo.InvariantCulture)
            )
        );
    }

    private async Task<IResult> CountsAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        QueryFilter filter = QueryFilters.Read(request.Query);
        Dictionary<QueryResult, long> counts = await _host.History.CountsAsync(filter, cancellationToken);

        QueryResultCounts byResult = new(
            counts.GetValueOrDefault(QueryResult.Blocked),
            counts.GetValueOrDefault(QueryResult.Resolved),
            counts.GetValueOrDefault(QueryResult.Cached),
            counts.GetValueOrDefault(QueryResult.Local),
            counts.GetValueOrDefault(QueryResult.Dropped)
        );

        return ApiJson.Ok(
            new QueryCountsResponse(
                byResult.Blocked + byResult.Resolved + byResult.Cached + byResult.Local + byResult.Dropped,
                byResult
            )
        );
    }

    /// <summary>Every query the filter matches as CSV, newest first, written a page at a time as it is read.</summary>
    private async Task ExportAsync(HttpContext context, CancellationToken cancellationToken)
    {
        QueryFilter filter = QueryFilters.Read(context.Request.Query);
        QueryDescriber describer = new(_host);

        HttpResponse response = context.Response;
        response.ContentType = "text/csv; charset=utf-8";
        response.Headers.ContentDisposition = "attachment; filename=\"queries.csv\"";

        StringBuilder text = new();
        text.Append("at,client,device,name,type,result,rcode,protocol,durationMs,answer,blockedBy,via\r\n");

        long? before = null;
        do
        {
            QueryPage page = await _host.History.PageAsync(filter, before, ExportPageSize, cancellationToken);
            foreach (QueryRow row in page.Items)
            {
                QueryResponse query = describer.Describe(row);
                CsvCell(text,ApiJson.FormatTimestamp(query.At)).Append(',');
                CsvCell(text,query.ClientAddress).Append(',');
                CsvCell(text,query.Device?.Name ?? query.Device?.Id).Append(',');
                CsvCell(text,query.Name).Append(',');
                CsvCell(text,query.Type).Append(',');
                CsvCell(text,JsonNamingPolicy.CamelCase.ConvertName(query.Result.ToString())).Append(',');
                CsvCell(text,query.Rcode).Append(',');
                CsvCell(text,query.Protocol).Append(',');
                CsvCell(text,query.DurationMs.ToString("0.###", CultureInfo.InvariantCulture)).Append(',');
                CsvCell(text,string.Join(" ", query.Answer.Select(static answer => answer.Data))).Append(',');
                CsvCell(text, BlockedByCell(query.Blocked)).Append(',');
                CsvCell(text,query.Via is null ? null : query.Via.Forwarder ?? "root");
                text.Append("\r\n");
            }

            await response.WriteAsync(text.ToString(), cancellationToken);
            text.Clear();
            before = page.NextBefore;
        }
        while (before is not null);
    }

    private async Task<IResult> DomainsAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        int limit = ApiQuery.Limit(request.Query);
        QueryDomainCursor? after = null;
        if (ApiQuery.Single(request.Query, "cursor") is string text)
        {
            if (!TryReadDomainCursor(text, out QueryDomainCursor cursor))
                return ApiProblem.BadRequest("cursor isn't one this list gave.");

            after = cursor;
        }

        QueryFilter filter = QueryFilters.Read(request.Query);
        QueryDomainPage page = await _host.History.DomainsAsync(filter, after, limit, cancellationToken);

        QueryDescriber describer = new(_host);
        return ApiJson.Ok(
            new QueryDomainPageResponse(
                [.. page.Items.Select(describer.Describe)],
                page.Next is QueryDomainCursor next ? DomainCursor(next) : null
            )
        );
    }

    /// <summary>
    /// Every name the filter's queries asked for as CSV, most asked first. The names are grouped in one read, since
    /// each page would group every row again, then written a page at a time.
    /// </summary>
    private async Task ExportDomainsAsync(HttpContext context, CancellationToken cancellationToken)
    {
        QueryFilter filter = QueryFilters.Read(context.Request.Query);
        QueryDomainPage all = await _host.History.DomainsAsync(filter, null, int.MaxValue, cancellationToken);
        QueryDescriber describer = new(_host);

        HttpResponse response = context.Response;
        response.ContentType = "text/csv; charset=utf-8";
        response.Headers.ContentDisposition = "attachment; filename=\"query-domains.csv\"";

        StringBuilder text = new();
        text.Append("name,queries,devices,firstAt,lastAt,blocked,resolved,cached,local,dropped,blockedBy\r\n");
        for (int i = 0; i < all.Items.Count; i++)
        {
            QueryDomainResponse domain = describer.Describe(all.Items[i]);
            QueryResultCounts counts = domain.ByResult;
            CsvCell(text, domain.Name).Append(',');
            text.Append(domain.Queries).Append(',');
            text.Append(domain.Devices).Append(',');
            CsvCell(text, ApiJson.FormatTimestamp(domain.FirstAt)).Append(',');
            CsvCell(text, ApiJson.FormatTimestamp(domain.LastAt)).Append(',');
            text.Append(counts.Blocked).Append(',');
            text.Append(counts.Resolved).Append(',');
            text.Append(counts.Cached).Append(',');
            text.Append(counts.Local).Append(',');
            text.Append(counts.Dropped).Append(',');
            CsvCell(text, BlockedByCell(domain.Blocked));
            text.Append("\r\n");

            if ((i + 1) % ExportPageSize == 0)
            {
                await response.WriteAsync(text.ToString(), cancellationToken);
                text.Clear();
            }
        }

        await response.WriteAsync(text.ToString(), cancellationToken);
    }

    /// <summary>A page of names' cursor: the last id counted, the last name's count, and the name, as base64url.
    /// </summary>
    internal static string DomainCursor(QueryDomainCursor cursor) =>
        Base64Url.EncodeToString(
            Encoding.UTF8.GetBytes(
                string.Create(CultureInfo.InvariantCulture, $"{cursor.LastId}.{cursor.Queries}.{cursor.Name}")
            )
        );

    internal static bool TryReadDomainCursor(string text, out QueryDomainCursor cursor)
    {
        cursor = default;
        if (!Base64Url.IsValid(text, out int length))
            return false;

        byte[] bytes = new byte[length];
        if (!Base64Url.TryDecodeFromChars(text, bytes, out int written))
            return false;

        string decoded = Encoding.UTF8.GetString(bytes, 0, written);
        int first = decoded.IndexOf('.', StringComparison.Ordinal);
        int second = first < 0 ? -1 : decoded.IndexOf('.', first + 1);
        if ((second < 0)
            || !long.TryParse(
                decoded.AsSpan(0, first),
                NumberStyles.None,
                CultureInfo.InvariantCulture,
                out long lastId
            )
            || !long.TryParse(
                decoded.AsSpan(first + 1, second - first - 1),
                NumberStyles.None,
                CultureInfo.InvariantCulture,
                out long queries
            )
            || (lastId < 1)
            || (queries < 1))
        {
            return false;
        }

        cursor = new QueryDomainCursor(lastId, queries, decoded[(second + 1)..]);
        return true;
    }

    /// <summary>What blocked a query or a name, as an export's blockedBy cell says it.</summary>
    private static string? BlockedByCell(QueryBlockedResponse? blocked) =>
        blocked is null ? null : blocked.ListName ?? blocked.Rule ?? "upstream";

    private async Task<IResult> DeleteAsync(HttpContext context, CancellationToken cancellationToken)
    {
        await _host.History.DeleteQueriesAsync(cancellationToken);
        _host.Log.Write(
            _host.GetClientEndPoint(context),
            "[" + ApiCaller.Require(context).User.Username + "] All query history was deleted."
        );

        return TypedResults.NoContent();
    }

    /// <summary>
    /// Appends a CSV cell. A value a spreadsheet would run as a formula gets a leading apostrophe, since a device's
    /// name is whatever its DHCP client sent.
    /// </summary>
    internal static StringBuilder CsvCell(StringBuilder text, string? value)
    {
        if (string.IsNullOrEmpty(value))
            return text;

        if (value[0] is '=' or '+' or '-' or '@' or '\t' or '\r')
            value = "'" + value;

        if (value.AsSpan().IndexOfAny(",\"\r\n") < 0)
            return text.Append(value);

        return text.Append('"').Append(value.Replace("\"", "\"\"", StringComparison.Ordinal)).Append('"');
    }
}
