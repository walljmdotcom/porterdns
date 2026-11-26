#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using DnsServerCore.Auth;
using DnsServerCore.Devices;
using DnsServerCore.Dhcp;
using DnsServerCore.Dns.ZoneManagers;
using DnsServerCore.Dns.Zones;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using TechnitiumLibrary.Net;

namespace DnsServerCore.Api;

/// <summary>
/// DHCP scopes, leases, reservations, and declined addresses under /api/v1/dhcp, in the dhcp section. Scopes are
/// keyed by name, and leases and reservations by MAC within a scope. Changes are made one at a time, and
/// <see cref="SaveChangesFilter"/> writes them to porter.db before the reply.
/// </summary>
internal sealed class DhcpEndpoints
{
    private readonly IApiHost _host;
    private readonly SemaphoreSlim _writeGate = new(1, 1);

    private DhcpEndpoints(IApiHost host)
    {
        _host = host;
    }

    private DhcpServer Dhcp => _host.Dhcp;

    public static void Map(RouteGroupBuilder api, IApiHost host)
    {
        DhcpEndpoints endpoints = new(host);
        RouteGroupBuilder dhcp = api.MapGroup("/dhcp").RequireSection(PermissionSection.DhcpServer);
        dhcp.AddEndpointFilter(SaveChangesFilter.ForDhcp(host));

        dhcp.MapGet("/scopes", endpoints.ListScopes);
        dhcp.MapPost("/scopes", endpoints.CreateScopeAsync);
        dhcp.MapGet("/scopes/{name}", endpoints.GetScope);
        dhcp.MapPut("/scopes/{name}", endpoints.ReplaceScopeAsync);
        dhcp.MapPatch("/scopes/{name}", endpoints.PatchScopeAsync);
        dhcp.MapDelete("/scopes/{name}", endpoints.DeleteScopeAsync);

        dhcp.MapGet("/leases", endpoints.ListLeases);
        dhcp.MapGet("/scopes/{name}/leases", endpoints.ListScopeLeases);
        dhcp.MapDelete("/scopes/{name}/leases/{mac}", endpoints.ReleaseLeaseAsync);

        dhcp.MapGet("/scopes/{name}/reservations", endpoints.ListReservations);
        dhcp.MapPost("/scopes/{name}/reservations", endpoints.AddReservationAsync);
        dhcp.MapPut("/scopes/{name}/reservations/{mac}", endpoints.ChangeReservationAsync);
        dhcp.MapDelete("/scopes/{name}/reservations/{mac}", endpoints.DeleteReservationAsync);

        dhcp.MapGet("/scopes/{name}/declined-addresses", endpoints.ListDeclined);
        dhcp.MapDelete("/scopes/{name}/declined-addresses/{address}", endpoints.ReturnDeclinedAsync);
    }

    private IResult ListScopes()
    {
        DateTime now = DateTime.UtcNow;
        List<DhcpScopeSummaryResponse> items =
            [.. SortedScopes().Select(scope => DhcpScopes.Summarize(scope, now))];

        return ApiJson.Ok(new ItemsResponse<DhcpScopeSummaryResponse>(items));
    }

    private IResult GetScope(string name) =>
        Find(name) is Scope scope ? ApiJson.Ok(DhcpScopes.Describe(scope)) : ApiProblem.NotFound();

    /// <summary>Creates a scope, turned off. A scope is turned on with PATCH, which binds the DHCP port.</summary>
    private async Task<IResult> CreateScopeAsync(HttpContext context, CancellationToken cancellationToken)
    {
        DhcpScopeRequest body = await ApiJson.ReadBodyAsync<DhcpScopeRequest>(context.Request, cancellationToken);

        await _writeGate.WaitAsync(cancellationToken);
        try
        {
            FieldErrors errors = new();
            if (DhcpScopes.Read(body, checkName: true, errors) is not DhcpScopeSettings settings)
                return errors.ToProblem();

            if (ZoneGrantMissing(context, settings, null) is ApiProblem forbidden)
                return forbidden;

            if (NamedLike(settings.Name, null) is not null)
                return ApiProblem.Conflict("A scope with this name exists.");

            if (Overlapping(settings, null) is ApiProblem overlap)
                return overlap;

            Scope scope = new(
                settings.Name,
                false,
                settings.FirstAddress,
                settings.LastAddress,
                settings.SubnetMask,
                _host.Log,
                Dhcp
            );
            DhcpScopes.Apply(scope, settings);
            await Dhcp.AddScopeAsync(scope);

            Logged(context, "DHCP scope was added: " + scope.Name);
            return ApiJson.Created(DhcpScopes.Describe(scope));
        }
        finally
        {
            _writeGate.Release();
        }
    }

    /// <summary>
    /// Replaces every setting of a scope; a different name renames it. A scope that is on keeps its subnet, since it
    /// listens on the interface in that subnet.
    /// </summary>
    private async Task<IResult> ReplaceScopeAsync(HttpContext context, string name, CancellationToken cancellationToken)
    {
        DhcpScopeRequest body = await ApiJson.ReadBodyAsync<DhcpScopeRequest>(context.Request, cancellationToken);

        await _writeGate.WaitAsync(cancellationToken);
        try
        {
            if (Find(name) is not Scope scope)
                return ApiProblem.NotFound();

            bool renamed = !string.Equals(body.Name, name, StringComparison.Ordinal);
            FieldErrors errors = new();
            if (DhcpScopes.Read(body, checkName: renamed, errors) is not DhcpScopeSettings settings)
                return errors.ToProblem();

            if ((ZoneGrantMissing(context, settings, scope) ?? ReservationDeleteMissing(context, settings, scope))
                is ApiProblem forbidden)
            {
                return forbidden;
            }

            if (renamed && (NamedLike(settings.Name, scope) is not null))
                return ApiProblem.Conflict("A scope with this name exists.");

            if (Overlapping(settings, scope) is ApiProblem overlap)
                return overlap;

            if (scope.Enabled && (!settings.SubnetMask.Equals(scope.SubnetMask)
                || !NetworkOf(settings.FirstAddress, settings.SubnetMask).Equals(scope.NetworkAddress)))
            {
                return ApiProblem.Conflict("Turn the scope off before moving it to another subnet.");
            }

            DhcpScopes.Apply(scope, settings);
            if (renamed)
                await Dhcp.RenameScopeAsync(name, settings.Name);

            Logged(
                context,
                renamed ? "DHCP scope " + name + " was updated and renamed to: " + settings.Name
                    : "DHCP scope was updated: " + name
            );
            return ApiJson.Ok(DhcpScopes.Describe(scope));
        }
        finally
        {
            _writeGate.Release();
        }
    }

    /// <summary>
    /// A merge patch of <c>enabled</c>. Turning a scope on finds the interface in its subnet, or listens on every
    /// address for relayed requests when none is, and binds the DHCP port.
    /// </summary>
    private async Task<IResult> PatchScopeAsync(HttpContext context, string name, CancellationToken cancellationToken)
    {
        MergePatch patch = await ApiJson.ReadMergePatchAsync(context.Request, cancellationToken);
        bool hasEnabled = patch.TryGetBoolean("enabled", out bool enabled);

        await _writeGate.WaitAsync(cancellationToken);
        try
        {
            if (Find(name) is not Scope scope)
                return ApiProblem.NotFound();

            if (patch.Errors.Count > 0)
                return ApiProblem.ValidationFailed(patch.Errors);

            if (hasEnabled && enabled && !scope.Enabled)
            {
                try
                {
                    await Dhcp.EnableScopeAsync(name, throwException: true);
                }
                catch (SocketException)
                {
                    return ApiProblem.PortInUse("Porter couldn't listen on DHCP port 67.");
                }
                catch (DhcpServerException)
                {
                    return ApiProblem.Conflict(
                        "Porter has no static address to serve this scope from. Give the interface in its subnet a "
                        + "static address."
                    );
                }

                Logged(context, "DHCP scope was enabled: " + name);
            }
            else if (hasEnabled && !enabled && scope.Enabled)
            {
                await Dhcp.DisableScopeAsync(name, throwException: true);
                Logged(context, "DHCP scope was disabled: " + name);
            }

            return ApiJson.Ok(DhcpScopes.Describe(scope));
        }
        finally
        {
            _writeGate.Release();
        }
    }

    /// <summary>Deletes a scope, releasing its leases.</summary>
    private async Task<IResult> DeleteScopeAsync(HttpContext context, string name, CancellationToken cancellationToken)
    {
        await _writeGate.WaitAsync(cancellationToken);
        try
        {
            if (Find(name) is null)
                return ApiProblem.NotFound();

            await Dhcp.DeleteScopeAsync(name);
            Logged(context, "DHCP scope was deleted: " + name);
            return TypedResults.NoContent();
        }
        finally
        {
            _writeGate.Release();
        }
    }

    /// <summary>Every scope's unexpired leases, by scope name and then address.</summary>
    private IResult ListLeases()
    {
        DateTime now = DateTime.UtcNow;
        List<DhcpLeaseResponse> items = [.. SortedScopes().SelectMany(scope => Leases(scope, now))];

        return ApiJson.Ok(new ItemsResponse<DhcpLeaseResponse>(items));
    }

    private IResult ListScopeLeases(string name)
    {
        if (Find(name) is not Scope scope)
            return ApiProblem.NotFound();

        return ApiJson.Ok(new ItemsResponse<DhcpLeaseResponse>([.. Leases(scope, DateTime.UtcNow)]));
    }

    /// <summary>Ends a lease. A reservation for the MAC stays, so the device gets the same address back.</summary>
    private async Task<IResult> ReleaseLeaseAsync(
        HttpContext context,
        string name,
        string mac,
        CancellationToken cancellationToken
    )
    {
        await _writeGate.WaitAsync(cancellationToken);
        try
        {
            if ((Find(name) is not Scope scope) || !MacAddress.TryParse(mac, out MacAddress parsed)
                || (scope.FindLease(parsed.ToBytes()) is not Lease lease))
            {
                return ApiProblem.NotFound();
            }

            scope.ReleaseLease(lease);

            Logged(context, "DHCP lease " + lease.Address + " for " + parsed + " was released in scope: " + name);
            return TypedResults.NoContent();
        }
        finally
        {
            _writeGate.Release();
        }
    }

    private IResult ListReservations(string name)
    {
        if (Find(name) is not Scope scope)
            return ApiProblem.NotFound();

        List<DhcpReservationResponse> items = [.. scope.ReservedLeases.Select(DhcpScopes.DescribeReservation)];
        return ApiJson.Ok(new ItemsResponse<DhcpReservationResponse>(items));
    }

    /// <summary>
    /// Reserves an address for a MAC, given directly or as a device's ID. With no address, the MAC's lease in the
    /// scope gives it, and that lease becomes reserved in place.
    /// </summary>
    private async Task<IResult> AddReservationAsync(
        HttpContext context,
        string name,
        CancellationToken cancellationToken
    )
    {
        DhcpReservationRequest body =
            await ApiJson.ReadBodyAsync<DhcpReservationRequest>(context.Request, cancellationToken);

        await _writeGate.WaitAsync(cancellationToken);
        try
        {
            if (Find(name) is not Scope scope)
                return ApiProblem.NotFound();

            FieldErrors errors = new();
            MacAddress? mac = ReservationMac(body, errors);
            IPAddress? address = null;

            if (body.Address is not null)
                address = DhcpScopes.Address(body.Address, "address", errors, required: true);
            else if (mac is MacAddress held)
                address = LiveLease(scope, held)?.Address;

            if ((address is null) && (body.Address is null) && !errors.Has("mac") && !errors.Has("deviceId"))
                errors.Add("address", "Required, since the device holds no lease in this scope.");

            DhcpReservation? reservation = CheckReservation(scope, mac, address, body.Hostname, body.Comment, errors);
            if (errors.Any || (reservation is null))
                return errors.ToProblem();

            if (ReservationOf(scope, reservation.Mac) is not null)
                return ApiProblem.Conflict("This MAC has a reservation in this scope.");

            if (AddressTaken(scope, reservation) is ApiProblem taken)
                return taken;

            if (!scope.TryReserve(reservation.ToLease()))
                return ApiProblem.Conflict("This MAC has a reservation in this scope.");

            Logged(
                context,
                "DHCP reservation " + reservation.Address + " for " + reservation.Mac + " was added in scope: " + name
            );
            return ApiJson.Created(DescribeReservation(scope, reservation.Mac));
        }
        finally
        {
            _writeGate.Release();
        }
    }

    /// <summary>
    /// Replaces a reservation's address, host name, and comment. The device's lease moves to a new address at its next
    /// renewal.
    /// </summary>
    private async Task<IResult> ChangeReservationAsync(
        HttpContext context,
        string name,
        string mac,
        CancellationToken cancellationToken
    )
    {
        DhcpReservationChangeRequest body =
            await ApiJson.ReadBodyAsync<DhcpReservationChangeRequest>(context.Request, cancellationToken);

        await _writeGate.WaitAsync(cancellationToken);
        try
        {
            if ((Find(name) is not Scope scope) || !MacAddress.TryParse(mac, out MacAddress parsed)
                || (ReservationOf(scope, parsed) is null))
            {
                return ApiProblem.NotFound();
            }

            FieldErrors errors = new();
            IPAddress? address = DhcpScopes.Address(body.Address, "address", errors, required: true);
            DhcpReservation? reservation =
                CheckReservation(scope, parsed, address, body.Hostname, body.Comment, errors);
            if (errors.Any || (reservation is null))
                return errors.ToProblem();

            if (AddressTaken(scope, reservation) is ApiProblem taken)
                return taken;

            scope.Unreserve(parsed.ToBytes());
            scope.TryReserve(reservation.ToLease());

            Logged(
                context,
                "DHCP reservation for " + parsed + " was changed to " + reservation.Address + " in scope: " + name
            );
            return ApiJson.Ok(DescribeReservation(scope, parsed));
        }
        finally
        {
            _writeGate.Release();
        }
    }

    /// <summary>Removes a reservation. The device's reserved lease, if it holds one, becomes dynamic.</summary>
    private async Task<IResult> DeleteReservationAsync(
        HttpContext context,
        string name,
        string mac,
        CancellationToken cancellationToken
    )
    {
        await _writeGate.WaitAsync(cancellationToken);
        try
        {
            if ((Find(name) is not Scope scope) || !MacAddress.TryParse(mac, out MacAddress parsed)
                || !scope.Unreserve(parsed.ToBytes()))
            {
                return ApiProblem.NotFound();
            }

            Logged(context, "DHCP reservation for " + parsed + " was removed from scope: " + name);
            return TypedResults.NoContent();
        }
        finally
        {
            _writeGate.Release();
        }
    }

    /// <summary>
    /// Addresses clients declined because another host answered on them, held out of the pool until
    /// <c>returnsAt</c>.
    /// </summary>
    private IResult ListDeclined(string name)
    {
        if (Find(name) is not Scope scope)
            return ApiProblem.NotFound();

        DateTime now = DateTime.UtcNow;
        List<DhcpDeclinedAddressResponse> items = [.. scope.DeclinedAddresses
            .Where(entry => entry.Value > now)
            .OrderBy(static entry => entry.Key.ConvertIpToNumber())
            .Select(static entry => new DhcpDeclinedAddressResponse(entry.Key.ToString(), entry.Value))];

        return ApiJson.Ok(new ItemsResponse<DhcpDeclinedAddressResponse>(items));
    }

    /// <summary>Returns a declined address to the pool now, once whatever host held it is gone.</summary>
    private async Task<IResult> ReturnDeclinedAsync(
        HttpContext context,
        string name,
        string address,
        CancellationToken cancellationToken
    )
    {
        await _writeGate.WaitAsync(cancellationToken);
        try
        {
            if ((Find(name) is not Scope scope) || !DhcpScopes.TryParseIpv4(address, out IPAddress? parsed)
                || !scope.DeclinedAddresses.TryGetValue(parsed, out DateTime returnsAt)
                || (returnsAt <= DateTime.UtcNow) || !scope.TryRemoveDeclinedAddress(parsed))
            {
                return ApiProblem.NotFound();
            }

            Logged(context, "Declined DHCP address " + parsed + " was returned to the pool of scope: " + name);
            return TypedResults.NoContent();
        }
        finally
        {
            _writeGate.Release();
        }
    }

    private Scope? Find(string name) => Dhcp.Scopes.TryGetValue(name, out Scope? scope) ? scope : null;

    private IEnumerable<Scope> SortedScopes() =>
        Dhcp.Scopes.Values.OrderBy(static scope => scope.Name, StringComparer.Ordinal);

    /// <summary>
    /// Another scope whose name differs only in case. Upstream kept each scope in a file named for it, so it never
    /// held two such scopes, and its scope files still import.
    /// </summary>
    private Scope? NamedLike(string name, Scope? self) =>
        Dhcp.Scopes.Values.FirstOrDefault(scope =>
            !ReferenceEquals(scope, self) && string.Equals(scope.Name, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// A 403 when the settings start adding lease names to DNS, or move them, and the caller can't write a zone the
    /// engine would write or make (see <see cref="LeaseZones"/>). This asks what a record's PTR option asks:
    /// zones: modify in the caller's own permissions, a token's set included, and modify on each zone written,
    /// which for a token is its maker's grant. The forward zone is checked when the domain is new to the scope, and
    /// the reverse zones when the domain or the range or mask is; a scope keeping both needs nothing more.
    /// </summary>
    private ApiProblem? ZoneGrantMissing(HttpContext context, DhcpScopeSettings settings, Scope? current)
    {
        if (!settings.AddToZone || (settings.DomainName is not string domain))
            return null;

        bool sameDomain = (current is not null) && current.DnsUpdates
            && string.Equals(current.DomainName, domain, StringComparison.OrdinalIgnoreCase);
        bool sameRange = (current is not null) && current.StartingAddress.Equals(settings.FirstAddress)
            && current.EndingAddress.Equals(settings.LastAddress) && current.SubnetMask.Equals(settings.SubnetMask);

        AuthZoneManager zones = _host.DnsServer.AuthZoneManager;
        List<LeaseZone> writes = [];
        if (!sameDomain && (LeaseZones.Forward(zones, domain) is LeaseZone forward))
            writes.Add(forward);

        if (!sameDomain || !sameRange)
        {
            foreach (LeaseZone zone in LeaseZones.ReverseForRange(
                zones,
                settings.FirstAddress,
                settings.LastAddress,
                settings.SubnetMask
            ))
            {
                if (!writes.Contains(zone))
                    writes.Add(zone);
            }
        }

        bool section = _host.AuthManager.IsPermitted(
            PermissionSection.Zones,
            ApiCaller.Require(context),
            PermissionFlag.Modify
        );

        foreach (LeaseZone zone in writes)
        {
            if (zone.MustMake)
            {
                if (!section)
                    return ApiProblem.Forbidden(PermissionSection.Zones, PermissionFlag.Modify);
            }
            else if (!section || !ZoneAccess.IsPermitted(_host, context, zone.Name, PermissionFlag.Modify))
            {
                return ApiProblem.Forbidden(PermissionSection.Zones, PermissionFlag.Modify, zone.Name);
            }
        }

        return null;
    }

    /// <summary>
    /// A 403 when a replacement drops a reservation the scope has and the caller, a token's set included, lacks
    /// dhcp: delete, which removing that reservation on its own would need.
    /// </summary>
    private ApiProblem? ReservationDeleteMissing(HttpContext context, DhcpScopeSettings settings, Scope scope)
    {
        HashSet<MacAddress> kept = [.. settings.Reservations.Select(static reservation => reservation.Mac)];
        bool drops = scope.ReservedLeases.Any(existing =>
            (existing.HardwareAddress.Length != 6)
            || !kept.Contains(MacAddress.FromBytes(existing.HardwareAddress)));

        UserSession caller = ApiCaller.Require(context);
        return drops && !_host.AuthManager.IsPermitted(PermissionSection.DhcpServer, caller, PermissionFlag.Delete)
            ? ApiProblem.Forbidden(PermissionSection.DhcpServer, PermissionFlag.Delete)
            : null;
    }

    /// <summary>A 422 naming the first scope whose range shares an address with this one.</summary>
    private ApiProblem? Overlapping(DhcpScopeSettings settings, Scope? self)
    {
        uint first = settings.FirstAddress.ConvertIpToNumber();
        uint last = settings.LastAddress.ConvertIpToNumber();

        foreach (Scope other in SortedScopes())
        {
            if (ReferenceEquals(other, self))
                continue;

            if ((first <= other.EndingAddress.ConvertIpToNumber())
                && (other.StartingAddress.ConvertIpToNumber() <= last))
            {
                FieldErrors errors = new();
                errors.Add(
                    "firstAddress",
                    "The range overlaps scope " + other.Name + ", " + other.StartingAddress + " to "
                        + other.EndingAddress + "."
                );
                return errors.ToProblem();
            }
        }

        return null;
    }

    /// <summary>The MAC a new reservation names: <c>mac</c>, or the MAC of the device <c>deviceId</c> names.</summary>
    private MacAddress? ReservationMac(DhcpReservationRequest body, FieldErrors errors)
    {
        if ((body.Mac is not null) && (body.DeviceId is not null))
        {
            errors.Add("deviceId", "Send mac or deviceId, not both.");
            return null;
        }

        if (body.DeviceId is not string id)
            return DhcpScopes.Mac(body.Mac, "mac", errors);

        if (_host.Devices.Get(id) is not DeviceView device)
        {
            errors.Add("deviceId", "No device has this ID.");
            return null;
        }

        if (device.Mac is not MacAddress mac)
        {
            errors.Add("deviceId", "This device is known only by its IP address, so it has no MAC to reserve for.");
            return null;
        }

        return mac;
    }

    /// <summary>Checks a reservation's fields against the scope's range and exclusions.</summary>
    private static DhcpReservation? CheckReservation(
        Scope scope,
        MacAddress? mac,
        IPAddress? address,
        string? hostname,
        string? comment,
        FieldErrors errors
    )
    {
        string? checkedHostname = DhcpScopes.Text(hostname, "hostname", errors);
        string? checkedComment = DhcpScopes.Text(comment, "comment", errors);

        if ((address is not null) && (DhcpScopes.ReservationAddressProblem(
                address,
                scope.StartingAddress,
                scope.EndingAddress,
                scope.Exclusions
            ) is string problem))
        {
            errors.Add("address", problem);
        }

        return (mac is MacAddress reserved) && (address is not null)
            ? new DhcpReservation(reserved, address, checkedHostname, checkedComment)
            : null;
    }

    /// <summary>A 409 when another MAC's reservation or unexpired lease holds the address.</summary>
    private static ApiProblem? AddressTaken(Scope scope, DhcpReservation reservation)
    {
        byte[] mac = reservation.Mac.ToBytes();

        if (scope.ReservedLeases.Any(existing =>
                existing.Address.Equals(reservation.Address) && !existing.HardwareAddress.AsSpan().SequenceEqual(mac)))
        {
            return ApiProblem.Conflict("Another device has this address reserved.");
        }

        DateTime now = DateTime.UtcNow;
        if (scope.Leases.Values.Any(lease =>
                reservation.Address.Equals(lease.Address) && (lease.LeaseExpires > now)
                && !lease.HardwareAddress.AsSpan().SequenceEqual(mac)))
        {
            return ApiProblem.Conflict("Another device holds a lease on this address.");
        }

        return null;
    }

    private static Lease? ReservationOf(Scope scope, MacAddress mac)
    {
        byte[] bytes = mac.ToBytes();
        return scope.ReservedLeases.FirstOrDefault(reservation =>
            reservation.HardwareAddress.AsSpan().SequenceEqual(bytes));
    }

    private static DhcpReservationResponse DescribeReservation(Scope scope, MacAddress mac) =>
        ReservationOf(scope, mac) is Lease reservation
            ? DhcpScopes.DescribeReservation(reservation)
            : throw new InvalidOperationException("The reservation just written isn't in the scope.");

    private static Lease? LiveLease(Scope scope, MacAddress mac) =>
        scope.FindLease(mac.ToBytes()) is Lease lease && (lease.LeaseExpires > DateTime.UtcNow) ? lease : null;

    private IEnumerable<DhcpLeaseResponse> Leases(Scope scope, DateTime now) =>
        scope.Leases.Values
            .Where(lease => (lease.Type != LeaseType.None) && (lease.Address is not null) && (lease.LeaseExpires > now))
            .OrderBy(static lease => lease.Address.ConvertIpToNumber())
            .Select(lease => new DhcpLeaseResponse(
                scope.Name,
                lease.Address.ToString(),
                DhcpScopes.HardwareAddress(lease.HardwareAddress),
                lease.HostName,
                lease.Type == LeaseType.Reserved ? ApiLeaseType.Reserved : ApiLeaseType.Dynamic,
                lease.LeaseExpires,
                lease.HardwareAddress.Length == 6
                    ? _host.Devices.IdOf(MacAddress.FromBytes(lease.HardwareAddress))
                    : null
            ));

    private static IPAddress NetworkOf(IPAddress address, IPAddress mask) =>
        IPAddressExtensions.ConvertNumberToIp(address.ConvertIpToNumber() & mask.ConvertIpToNumber());

    private void Logged(HttpContext context, string message) =>
        _host.Log.Write(
            _host.GetClientEndPoint(context),
            "[" + ApiCaller.Require(context).User.Username + "] " + message
        );
}
