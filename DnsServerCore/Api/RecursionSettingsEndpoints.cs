#nullable enable

using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DnsServerCore.Dns;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using TechnitiumLibrary.Net;

namespace DnsServerCore.Api;

/// <param name="Allow">Who may recurse: anyone, privateNetworks, listed (the AllowedFrom networks), or nobody.</param>
internal sealed record RecursionSettingsResponse(
    string Allow,
    IReadOnlyList<string> AllowedFrom,
    bool DnssecValidation,
    bool QnameMinimization,
    bool RandomizeCase,
    int Retries,
    int TimeoutMs,
    int Concurrency,
    int MaxStackCount
);

internal sealed record RecursionSettingsRequest(
    string? Allow,
    IReadOnlyList<string?>? AllowedFrom,
    bool? DnssecValidation,
    bool? QnameMinimization,
    bool? RandomizeCase,
    int? Retries,
    int? TimeoutMs,
    int? Concurrency,
    int? MaxStackCount
);

/// <summary>
/// /api/v1/settings/recursion: who may use the server to resolve names it isn't authoritative for, and how the
/// resolver asks. <c>allowedFrom</c> is kept whatever <c>allow</c> says, so switching back to the list restores it.
/// </summary>
internal sealed class RecursionSettingsEndpoints
{
    private readonly SettingsStore _store;

    private RecursionSettingsEndpoints(SettingsStore store)
    {
        _store = store;
    }

    public static void Map(RouteGroupBuilder settings, SettingsStore store)
    {
        RecursionSettingsEndpoints endpoints = new(store);
        settings.MapGet("/recursion", endpoints.Get);
        settings.MapPut("/recursion", endpoints.ReplaceAsync);
    }

    private IResult Get() => ApiJson.Ok(Describe(_store.Server));

    private async Task<IResult> ReplaceAsync(HttpContext context, CancellationToken cancellationToken)
    {
        RecursionSettingsRequest body = await ApiJson.ReadBodyAsync<RecursionSettingsRequest>(
            context.Request,
            cancellationToken
        );

        await _store.Gate.WaitAsync(cancellationToken);
        try
        {
            FieldErrors errors = new();
            DnsServerRecursion allow = body.Allow switch
            {
                "anyone" => DnsServerRecursion.Allow,
                "privateNetworks" => DnsServerRecursion.AllowOnlyForPrivateNetworks,
                "listed" => DnsServerRecursion.UseSpecifiedNetworkACL,
                "nobody" => DnsServerRecursion.Deny,
                null => Invalid(errors, FieldErrors.Required),
                _ => Invalid(errors, "Must be anyone, privateNetworks, listed, or nobody."),
            };

            List<NetworkAccessControl> allowedFrom = errors.AccessList(body.AllowedFrom, "allowedFrom");
            bool dnssecValidation = errors.Flag(body.DnssecValidation, "dnssecValidation");
            bool qnameMinimization = errors.Flag(body.QnameMinimization, "qnameMinimization");
            bool randomizeCase = errors.Flag(body.RandomizeCase, "randomizeCase");
            int retries = errors.Number(body.Retries, "retries", 1, 10);
            int timeoutMs = errors.Number(body.TimeoutMs, "timeoutMs", 1000, 10000);
            int concurrency = errors.Number(body.Concurrency, "concurrency", 1, 4);
            int maxStackCount = errors.Number(body.MaxStackCount, "maxStackCount", 10, 30);

            if (errors.Any)
                return errors.ToProblem();

            DnsServer server = _store.Server;
            server.Recursion = allow;
            server.RecursionNetworkACL = allowedFrom;
            server.DnssecValidation = dnssecValidation;
            server.QnameMinimization = qnameMinimization;
            server.RandomizeName = randomizeCase;
            server.ResolverRetries = retries;
            server.ResolverTimeout = timeoutMs;
            server.ResolverConcurrency = concurrency;
            server.ResolverMaxStackCount = maxStackCount;

            await _store.SavedAsync(context, "Recursion");
            return ApiJson.Ok(Describe(server));
        }
        finally
        {
            _store.Gate.Release();
        }
    }

    private static DnsServerRecursion Invalid(FieldErrors errors, string message)
    {
        errors.Add("allow", message);
        return DnsServerRecursion.Deny;
    }

    private static RecursionSettingsResponse Describe(DnsServer server) =>
        new(
            server.Recursion switch
            {
                DnsServerRecursion.Allow => "anyone",
                DnsServerRecursion.AllowOnlyForPrivateNetworks => "privateNetworks",
                DnsServerRecursion.UseSpecifiedNetworkACL => "listed",
                _ => "nobody",
            },
            [.. (server.RecursionNetworkACL ?? []).Select(static entry => entry.ToString())],
            server.DnssecValidation,
            server.QnameMinimization,
            server.RandomizeName,
            server.ResolverRetries,
            server.ResolverTimeout,
            server.ResolverConcurrency,
            server.ResolverMaxStackCount
        );
}
