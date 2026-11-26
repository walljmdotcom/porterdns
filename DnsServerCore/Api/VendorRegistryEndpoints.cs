#nullable enable

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using DnsServerCore.Auth;
using DnsServerCore.Devices;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;

namespace DnsServerCore.Api;

internal sealed record VendorRegistryCountResponse(ApiVendorBlock Block, int Entries);

/// <param name="Version">A hash of the rows in use; null when no registry could be read.</param>
/// <param name="RefreshedAt">The last successful download, by the server or by the snapshot script.</param>
/// <param name="LastError">Why the last download failed, or null when it succeeded.</param>
internal sealed record VendorRegistryResponse(
    string? Version,
    DateTime? RefreshedAt,
    DateTime NextRefreshAt,
    int RefreshIntervalDays,
    string? LastError,
    IReadOnlyList<VendorRegistryCountResponse> Registries
);

/// <summary>The IEEE registries vendors come from, under /api/v1/vendor-registry, in the devices section.</summary>
internal sealed class VendorRegistryEndpoints
{
    private readonly IApiHost _host;

    private VendorRegistryEndpoints(IApiHost host)
    {
        _host = host;
    }

    public static void Map(RouteGroupBuilder api, IApiHost host)
    {
        VendorRegistryEndpoints endpoints = new(host);
        RouteGroupBuilder registry = api.MapGroup("/vendor-registry").RequireSection(PermissionSection.Devices);

        registry.MapGet("", endpoints.GetAsync);
        registry.MapPatch("", endpoints.PatchAsync);
        registry.MapPost("/refresh", endpoints.Refresh);
    }

    private async Task<IResult> GetAsync() => ApiJson.Ok(await DescribeAsync());

    /// <summary>A merge patch of <c>refreshIntervalDays</c>.</summary>
    private async Task<IResult> PatchAsync(HttpContext context, CancellationToken cancellationToken)
    {
        MergePatch patch = await ApiJson.ReadMergePatchAsync(context.Request, cancellationToken);

        bool hasInterval = patch.TryGetInt32("refreshIntervalDays", out int days);
        if (hasInterval
            && ((days < VendorRegistry.MinRefreshIntervalDays) || (days > VendorRegistry.MaxRefreshIntervalDays)))
        {
            patch.Errors["refreshIntervalDays"] =
            [
                "Must be from " + VendorRegistry.MinRefreshIntervalDays + " to "
                    + VendorRegistry.MaxRefreshIntervalDays + " days.",
            ];
        }

        if (patch.Errors.Count > 0)
            return ApiProblem.ValidationFailed(patch.Errors);

        if (hasInterval)
        {
            await _host.VendorRegistry.SetRefreshIntervalAsync(days, cancellationToken);
            _host.Log.Write(
                _host.GetClientEndPoint(context),
                "[" + ApiCaller.Require(context).User.Username + "] The vendor registry now refreshes every " + days
                    + " days."
            );
        }

        return ApiJson.Ok(await DescribeAsync());
    }

    /// <summary>Starts a download, or joins the one running. A notice reports how it ended.</summary>
    private Accepted Refresh(HttpContext context)
    {
        _ = _host.VendorRegistry.RefreshAsync();
        _host.Log.Write(
            _host.GetClientEndPoint(context),
            "[" + ApiCaller.Require(context).User.Username + "] Asked for a vendor registry download."
        );

        return TypedResults.Accepted((string?)null);
    }

    private async Task<VendorRegistryResponse> DescribeAsync()
    {
        VendorRegistryStatus status = await _host.VendorRegistry.GetStatusAsync();
        List<VendorRegistryCountResponse> registries = [];

        if (status.Table is VendorTable table)
        {
            foreach (VendorBlock block in Enum.GetValues<VendorBlock>())
                registries.Add(new VendorRegistryCountResponse(DeviceEndpoints.ToApi(block), table.Count(block)));
        }

        return new VendorRegistryResponse(
            status.Table?.Version,
            status.RefreshedAt,
            status.NextRefreshAt,
            status.RefreshIntervalDays,
            status.LastError,
            registries
        );
    }
}
