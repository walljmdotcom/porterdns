#nullable enable

using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DnsServerCore.Dns;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using TechnitiumLibrary.Net;

namespace DnsServerCore.Api;

/// <summary>
/// The most queries per minute from one address block of <paramref name="PrefixLength"/> bits, over UDP and over
/// TCP. A /32 or /128 block is one device. 0 sets no limit for that protocol.
/// </summary>
internal sealed record PrefixLimit(int PrefixLength, int UdpPerMinute, int TcpPerMinute);

/// <param name="SampleMinutes">How many minutes of queries count toward a limit.</param>
/// <param name="UdpTruncationPercent">
/// The share of over-limit UDP queries answered with an empty truncated reply, which tells a well-behaved client to
/// retry over TCP. The rest are dropped.
/// </param>
internal sealed record RateLimitSettingsResponse(
    IReadOnlyList<PrefixLimit> Ipv4Limits,
    IReadOnlyList<PrefixLimit> Ipv6Limits,
    int SampleMinutes,
    int UdpTruncationPercent,
    IReadOnlyList<string> BypassNetworks
);

internal sealed record PrefixLimitRequest(int? PrefixLength, int? UdpPerMinute, int? TcpPerMinute);

internal sealed record RateLimitSettingsRequest(
    IReadOnlyList<PrefixLimitRequest?>? Ipv4Limits,
    IReadOnlyList<PrefixLimitRequest?>? Ipv6Limits,
    int? SampleMinutes,
    int? UdpTruncationPercent,
    IReadOnlyList<string?>? BypassNetworks
);

/// <summary>
/// /api/v1/settings/rate-limiting: queries-per-minute limits per address block, what happens over the limit, and
/// the networks never limited. Loopback is never limited either. A field error in a limit is reported under its
/// index, such as <c>ipv4Limits[0].udpPerMinute</c>.
/// </summary>
internal sealed class RateLimitSettingsEndpoints
{
    private readonly SettingsStore _store;

    private RateLimitSettingsEndpoints(SettingsStore store)
    {
        _store = store;
    }

    public static void Map(RouteGroupBuilder settings, SettingsStore store)
    {
        RateLimitSettingsEndpoints endpoints = new(store);
        settings.MapGet("/rate-limiting", endpoints.Get);
        settings.MapPut("/rate-limiting", endpoints.ReplaceAsync);
    }

    private IResult Get() => ApiJson.Ok(Describe(_store.Server));

    private async Task<IResult> ReplaceAsync(HttpContext context, CancellationToken cancellationToken)
    {
        RateLimitSettingsRequest body = await ApiJson.ReadBodyAsync<RateLimitSettingsRequest>(
            context.Request,
            cancellationToken
        );

        await _store.Gate.WaitAsync(cancellationToken);
        try
        {
            FieldErrors errors = new();
            Dictionary<int, (int, int)> ipv4 = ReadLimits(body.Ipv4Limits, "ipv4Limits", 32, errors);
            Dictionary<int, (int, int)> ipv6 = ReadLimits(body.Ipv6Limits, "ipv6Limits", 128, errors);
            int sampleMinutes = errors.Number(body.SampleMinutes, "sampleMinutes", 1, 60);
            int truncation = errors.Number(body.UdpTruncationPercent, "udpTruncationPercent", 0, 100);
            List<NetworkAddress> bypass = errors.Networks(body.BypassNetworks, "bypassNetworks");

            if (errors.Any)
                return errors.ToProblem();

            DnsServer server = _store.Server;
            server.QpmLimitSampleMinutes = sampleMinutes;
            server.QpmLimitUdpTruncationPercentage = truncation;
            server.QpmLimitBypassList = bypass;
            server.QpmPrefixLimitsIPv4 = ipv4;
            server.QpmPrefixLimitsIPv6 = ipv6;

            await _store.SavedAsync(context, "Rate limiting");
            return ApiJson.Ok(Describe(server));
        }
        finally
        {
            _store.Gate.Release();
        }
    }

    private static Dictionary<int, (int, int)> ReadLimits(
        IReadOnlyList<PrefixLimitRequest?>? limits,
        string field,
        int maxPrefixLength,
        FieldErrors errors
    )
    {
        Dictionary<int, (int, int)> parsed = [];
        if (limits is null)
        {
            errors.Add(field, FieldErrors.Required);
            return parsed;
        }

        if (limits.Count > FieldErrors.MaxListLength)
        {
            errors.Add(field, "List at most 255 limits.");
            return parsed;
        }

        for (int i = 0; i < limits.Count; i++)
        {
            string at = field + "[" + i.ToString(CultureInfo.InvariantCulture) + "]";
            if (limits[i] is not PrefixLimitRequest limit)
            {
                errors.Add(at, FieldErrors.Required);
                continue;
            }

            int prefixLength = errors.Number(limit.PrefixLength, at + ".prefixLength", 0, maxPrefixLength);
            int udp = errors.Number(limit.UdpPerMinute, at + ".udpPerMinute", 0, int.MaxValue);
            int tcp = errors.Number(limit.TcpPerMinute, at + ".tcpPerMinute", 0, int.MaxValue);

            if (!errors.Has(at + ".prefixLength") && !parsed.TryAdd(prefixLength, (udp, tcp)))
                errors.Add(at + ".prefixLength", "Each block size can have one limit.");
        }

        return parsed;
    }

    private static RateLimitSettingsResponse Describe(DnsServer server) =>
        new(
            Limits(server.QpmPrefixLimitsIPv4),
            Limits(server.QpmPrefixLimitsIPv6),
            server.QpmLimitSampleMinutes,
            server.QpmLimitUdpTruncationPercentage,
            [.. (server.QpmLimitBypassList ?? []).Select(static network => network.ToString())]
        );

    private static List<PrefixLimit> Limits(IReadOnlyDictionary<int, (int Udp, int Tcp)> limits) =>
        [.. limits
            .OrderByDescending(static limit => limit.Key)
            .Select(static limit => new PrefixLimit(limit.Key, limit.Value.Udp, limit.Value.Tcp))];
}
