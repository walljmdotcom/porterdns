#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DnsServerCore.Auth;
using DnsServerCore.Devices;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace DnsServerCore.Api;

internal enum ApiDeviceNameSource : byte
{
    Console,
    Dhcp,
    ReverseDns,
    None,
}

internal enum ApiVendorBlock : byte
{
    MaL,
    MaM,
    MaS,
    Iab,
    Cid,
}

internal enum ApiLeaseType : byte
{
    Dynamic,
    Reserved,
}

/// <param name="Name">The registrant as the registry writes it; <c>Private</c> for a private registration.</param>
internal sealed record DeviceVendorResponse(string Name, ApiVendorBlock Block, int PrefixBits);

internal sealed record DeviceLeaseResponse(string Scope, string Address, ApiLeaseType Type, DateTime ExpiresAt);

/// <param name="Mac">Null for a device seen only by its IP address.</param>
/// <param name="RandomizedMac">The locally administered bit is set and no registry holds the address.</param>
/// <param name="Addresses">Most recent first.</param>
/// <param name="Online">Seen in the last 10 minutes.</param>
/// <param name="QueriesToday">Null until the query log counts per device.</param>
/// <param name="BlockedToday">Null until the query log counts per device.</param>
internal sealed record DeviceResponse(
    string Id,
    string? Name,
    ApiDeviceNameSource NameSource,
    string? Mac,
    bool RandomizedMac,
    DeviceVendorResponse? Vendor,
    IReadOnlyList<string> Addresses,
    DateTime LastSeenAt,
    bool Online,
    DeviceLeaseResponse? Lease,
    long? QueriesToday,
    long? BlockedToday
);

/// <summary>
/// Devices under /api/v1/devices, in the devices section. A device's ID is the registry's own, never its MAC.
/// </summary>
internal sealed class DeviceEndpoints
{
    public static readonly TimeSpan DefaultSince = TimeSpan.FromDays(7);
    public static readonly TimeSpan OnlineWithin = TimeSpan.FromMinutes(10);

    private readonly IApiHost _host;

    private DeviceEndpoints(IApiHost host)
    {
        _host = host;
    }

    public static void Map(RouteGroupBuilder api, IApiHost host)
    {
        DeviceEndpoints endpoints = new(host);
        RouteGroupBuilder devices = api.MapGroup("/devices").RequireSection(PermissionSection.Devices);

        devices.MapGet("", endpoints.ListAsync);
        devices.MapGet("/{id}", endpoints.GetAsync);
        devices.MapPatch("/{id}", endpoints.PatchAsync);
    }

    /// <summary>Devices seen at or after <c>since</c>, an RFC 3339 time that defaults to 7 days ago.</summary>
    private async Task<IResult> ListAsync(HttpRequest request)
    {
        DateTime now = DateTime.UtcNow;
        DateTime since = now - DefaultSince;

        if (ApiQuery.Single(request.Query, "since") is string text)
        {
            if (!DateTimeOffset.TryParse(
                    text,
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal,
                    out DateTimeOffset parsed
                ))
            {
                return ApiProblem.BadRequest("since must be an RFC 3339 time, such as 2026-11-19T14:02:11Z.");
            }

            since = parsed.UtcDateTime;
        }

        VendorTable? vendors = await _host.VendorRegistry.GetTableAsync();
        List<DeviceResponse> items = [.. _host.Devices.List(since).Select(device => Describe(device, vendors, now))];

        return ApiJson.Ok(new ItemsResponse<DeviceResponse>(items));
    }

    private async Task<IResult> GetAsync(string id)
    {
        if (_host.Devices.Get(id) is not DeviceView device)
            return ApiProblem.NotFound();

        VendorTable? vendors = await _host.VendorRegistry.GetTableAsync();
        return ApiJson.Ok(Describe(device, vendors, DateTime.UtcNow));
    }

    /// <summary>
    /// A merge patch of <c>name</c>: a string names the device in the console, and null goes back to the name from
    /// its lease or reverse DNS.
    /// </summary>
    private async Task<IResult> PatchAsync(HttpContext context, string id, CancellationToken cancellationToken)
    {
        if (_host.Devices.Get(id) is null)
            return ApiProblem.NotFound();

        MergePatch patch = await ApiJson.ReadMergePatchAsync(context.Request, cancellationToken);

        bool hasName = patch.TryGetString("name", nullable: true, out string? name);
        if (hasName && (name is not null))
        {
            name = name.Trim();

            if (name.Length == 0)
                patch.Errors["name"] = ["Enter a name, or send null for the automatic name."];
            else if (name.Length > DeviceRegistry.MaxNameLength)
                patch.Errors["name"] = ["Use at most " + DeviceRegistry.MaxNameLength + " characters."];
            else if (name.Any(char.IsControl))
                patch.Errors["name"] = ["A name can't hold control characters."];
        }

        if (patch.Has("groupId"))
            patch.Errors["groupId"] = ["Device groups arrive with blocking."];

        if (patch.Errors.Count > 0)
            return ApiProblem.ValidationFailed(patch.Errors);

        DeviceView? device = hasName
            ? await _host.Devices.RenameAsync(id, name, cancellationToken)
            : _host.Devices.Get(id);

        if (device is null)
            return ApiProblem.NotFound();

        if (hasName)
        {
            _host.Log.Write(
                _host.GetClientEndPoint(context),
                "[" + ApiCaller.Require(context).User.Username + "] Device " + id
                    + (name is null ? " went back to its automatic name." : " was renamed to: " + name)
            );
        }

        VendorTable? vendors = await _host.VendorRegistry.GetTableAsync();
        return ApiJson.Ok(Describe(device, vendors, DateTime.UtcNow));
    }

    internal static DeviceResponse Describe(DeviceView device, VendorTable? vendors, DateTime now)
    {
        DeviceVendorResponse? vendor = null;
        bool randomized = false;

        if (device.Mac is MacAddress mac)
        {
            VendorMatch? match = vendors?.Find(mac);
            randomized = VendorTable.IsRandomized(mac, match);

            if (match is VendorMatch found)
                vendor = new DeviceVendorResponse(found.Name, ToApi(found.Block), found.PrefixBits);
        }

        DeviceLeaseResponse? lease = device.Lease is DeviceLease held
            ? new DeviceLeaseResponse(
                held.Scope,
                held.Address.ToString(),
                held.Reserved ? ApiLeaseType.Reserved : ApiLeaseType.Dynamic,
                held.ExpiresAt
            )
            : null;

        return new DeviceResponse(
            device.Id,
            device.Name,
            device.NameSource switch
            {
                DeviceNameSource.Console => ApiDeviceNameSource.Console,
                DeviceNameSource.Dhcp => ApiDeviceNameSource.Dhcp,
                DeviceNameSource.ReverseDns => ApiDeviceNameSource.ReverseDns,
                _ => ApiDeviceNameSource.None,
            },
            device.Mac?.ToString(),
            randomized,
            vendor,
            [.. device.Addresses.Select(static address => address.ToString())],
            device.LastSeenAt,
            now - device.LastSeenAt < OnlineWithin,
            lease,
            null,
            null
        );
    }

    internal static ApiVendorBlock ToApi(VendorBlock block) =>
        block switch
        {
            VendorBlock.MaL => ApiVendorBlock.MaL,
            VendorBlock.MaM => ApiVendorBlock.MaM,
            VendorBlock.MaS => ApiVendorBlock.MaS,
            VendorBlock.Iab => ApiVendorBlock.Iab,
            VendorBlock.Cid => ApiVendorBlock.Cid,
            _ => throw new ArgumentOutOfRangeException(nameof(block), block, null),
        };
}
