#nullable enable

using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DnsServerCore.Rebinding;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using TechnitiumLibrary.Net;

namespace DnsServerCore.Api;

/// <param name="PrivateNetworks">An answer pointing into one of these is dropped.</param>
/// <param name="PrivateDomains">Names that, with the names under them, may point into those networks.</param>
/// <param name="BypassNetworks">Clients whose answers are never filtered.</param>
internal sealed record RebindingSettingsResponse(
    bool Enabled,
    IReadOnlyList<string> PrivateNetworks,
    IReadOnlyList<string> PrivateDomains,
    IReadOnlyList<string> BypassNetworks
);

internal sealed record RebindingSettingsRequest(
    bool? Enabled,
    IReadOnlyList<string?>? PrivateNetworks,
    IReadOnlyList<string?>? PrivateDomains,
    IReadOnlyList<string?>? BypassNetworks
);

/// <summary>
/// /api/v1/settings/rebinding: whether answers that point a public name into a private network are dropped, which
/// networks are private, and which names and clients are left alone. Upstream had this as an app.
/// </summary>
internal sealed class RebindingSettingsEndpoints
{
    private readonly SettingsStore _store;

    private RebindingSettingsEndpoints(SettingsStore store)
    {
        _store = store;
    }

    public static void Map(RouteGroupBuilder settings, SettingsStore store)
    {
        RebindingSettingsEndpoints endpoints = new(store);
        settings.MapGet("/rebinding", endpoints.Get);
        settings.MapPut("/rebinding", endpoints.ReplaceAsync);
    }

    private IResult Get() => ApiJson.Ok(Describe(_store.Host.Rebinding.Settings));

    private async Task<IResult> ReplaceAsync(HttpContext context, CancellationToken cancellationToken)
    {
        RebindingSettingsRequest body = await ApiJson.ReadBodyAsync<RebindingSettingsRequest>(
            context.Request,
            cancellationToken
        );

        await _store.Gate.WaitAsync(cancellationToken);
        try
        {
            FieldErrors errors = new();
            bool enabled = errors.Flag(body.Enabled, "enabled");
            List<NetworkAddress> privateNetworks = errors.Networks(body.PrivateNetworks, "privateNetworks");
            List<NetworkAddress> bypassNetworks = errors.Networks(body.BypassNetworks, "bypassNetworks");
            List<string> privateDomains = errors.List(
                body.PrivateDomains,
                "privateDomains",
                static (string text, [NotNullWhen(true)] out string? name) =>
                    ApiDomainName.TryNormalize(text, out name) && (name.Length > 0),
                "isn't a domain name."
            );

            if (enabled && !errors.Has("privateNetworks") && (privateNetworks.Count == 0))
                errors.Add("privateNetworks", "List at least one network, or turn protection off.");

            if (errors.Any)
                return errors.ToProblem();

            RebindingSettings settings = new(enabled, privateNetworks, privateDomains, bypassNetworks);
            await _store.Host.Rebinding.SetAsync(settings, cancellationToken);
            _store.Logged(context, "Rebinding protection");

            return ApiJson.Ok(Describe(_store.Host.Rebinding.Settings));
        }
        finally
        {
            _store.Gate.Release();
        }
    }

    private static RebindingSettingsResponse Describe(RebindingSettings settings) =>
        new(
            settings.Enabled,
            [.. settings.PrivateNetworks.Select(static network => network.ToString())],
            settings.PrivateDomains,
            [.. settings.BypassNetworks.Select(static network => network.ToString())]
        );
}
