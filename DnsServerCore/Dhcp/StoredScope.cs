#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DnsServerCore.Data;
using Microsoft.Data.Sqlite;

namespace DnsServerCore.Dhcp;

/// <summary>One DHCP scope as porter.db holds it: its row and the rows of everything it keeps.</summary>
/// <remarks>The rows' scope ids are the stored scope's when read, and 0 when captured from memory.</remarks>
internal sealed record StoredScope(
    DhcpScopeRow Scope,
    List<DhcpScopeAddressRow> Addresses,
    List<DhcpScopeNameRow> Names,
    List<DhcpScopeStaticRouteRow> StaticRoutes,
    List<DhcpScopeVendorInfoRow> VendorInfo,
    List<DhcpScopeOptionRow> Options,
    List<DhcpScopeExclusionRow> Exclusions,
    List<DhcpLeaseRow> Leases,
    List<DhcpDeclinedAddressRow> DeclinedAddresses
)
{
    public const string DnsList = "dns";
    public const string WinsList = "wins";
    public const string NtpList = "ntp";
    public const string CapwapList = "capwap";
    public const string TftpList = "tftp";
    public const string SearchList = "search";

    /// <summary>Reads every scope as of one commit.</summary>
    /// <returns>
    /// The scopes, or null when porter.db doesn't hold them yet and upstream's files are still to import.
    /// </returns>
    public static async Task<List<StoredScope>?> ReadAllAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken
    )
    {
        await using SqliteTransaction transaction = connection.BeginTransaction(deferred: true);
        SqliteConnection c = connection;
        CancellationToken ct = cancellationToken;

        List<DateTimeOffset> imported = await DhcpCommands.SelectDhcpImportAsync(c, ct).ToListAsync(ct);
        List<DhcpScopeRow> scopes = await DhcpCommands.SelectDhcpScopesAsync(c, ct).ToListAsync(ct);
        if (imported.Count == 0)
        {
            if (scopes.Count > 0)
                throw Damaged("it holds scopes but no record of their import");

            return null;
        }

        Dictionary<long, List<DhcpScopeAddressRow>> addresses =
            await RowGroups.ReadAsync(DhcpCommands.SelectDhcpScopeAddressesAsync(c, ct), static r => r.ScopeId, ct);
        Dictionary<long, List<DhcpScopeNameRow>> names =
            await RowGroups.ReadAsync(DhcpCommands.SelectDhcpScopeNamesAsync(c, ct), static r => r.ScopeId, ct);
        Dictionary<long, List<DhcpScopeStaticRouteRow>> routes =
            await RowGroups.ReadAsync(DhcpCommands.SelectDhcpScopeStaticRoutesAsync(c, ct), static r => r.ScopeId, ct);
        Dictionary<long, List<DhcpScopeVendorInfoRow>> vendorInfo =
            await RowGroups.ReadAsync(DhcpCommands.SelectDhcpScopeVendorInfoAsync(c, ct), static r => r.ScopeId, ct);
        Dictionary<long, List<DhcpScopeOptionRow>> options =
            await RowGroups.ReadAsync(DhcpCommands.SelectDhcpScopeOptionsAsync(c, ct), static r => r.ScopeId, ct);
        Dictionary<long, List<DhcpScopeExclusionRow>> exclusions =
            await RowGroups.ReadAsync(DhcpCommands.SelectDhcpScopeExclusionsAsync(c, ct), static r => r.ScopeId, ct);
        Dictionary<long, List<DhcpLeaseRow>> leases =
            await RowGroups.ReadAsync(DhcpCommands.SelectDhcpLeasesAsync(c, ct), static r => r.ScopeId, ct);
        Dictionary<long, List<DhcpDeclinedAddressRow>> declined =
            await RowGroups.ReadAsync(DhcpCommands.SelectDhcpDeclinedAddressesAsync(c, ct), static r => r.ScopeId, ct);

        return
        [
            .. scopes.Select(scope => new StoredScope(
                scope,
                RowGroups.Of(addresses, scope.Id),
                RowGroups.Of(names, scope.Id),
                RowGroups.Of(routes, scope.Id),
                RowGroups.Of(vendorInfo, scope.Id),
                RowGroups.Of(options, scope.Id),
                RowGroups.Of(exclusions, scope.Id),
                RowGroups.Of(leases, scope.Id),
                RowGroups.Of(declined, scope.Id)
            )),
        ];
    }

    /// <summary>
    /// Replaces each named scope's rows with its scope in <paramref name="scopes"/>, in one transaction that waits for
    /// the disk. A name with no scope there is deleted.
    /// </summary>
    public static async Task WriteAsync(
        SqliteConnection connection,
        IReadOnlyCollection<string> names,
        IReadOnlyList<StoredScope> scopes,
        CancellationToken cancellationToken
    )
    {
        await DataStore.UseFullSyncAsync(connection, cancellationToken);
        await using SqliteTransaction transaction = connection.BeginTransaction();

        foreach (string name in names)
        {
            await DhcpCommands.DeleteDhcpScopeAsync(connection, name, cancellationToken)
                .ExecuteAsync(cancellationToken);
        }

        foreach (StoredScope scope in scopes)
            await scope.InsertAsync(connection, cancellationToken);

        await transaction.CommitAsync(cancellationToken);
    }

    /// <summary>
    /// Replaces every scope with <paramref name="scopes"/>, in one transaction that waits for the disk, and records
    /// that the scopes live in porter.db when it doesn't say so yet.
    /// </summary>
    public static async Task WriteAllAsync(
        SqliteConnection connection,
        IReadOnlyList<StoredScope> scopes,
        CancellationToken cancellationToken
    )
    {
        await DataStore.UseFullSyncAsync(connection, cancellationToken);
        await using SqliteTransaction transaction = connection.BeginTransaction();

        await DhcpCommands.DeleteDhcpScopesAsync(connection, cancellationToken).ExecuteAsync(cancellationToken);
        foreach (StoredScope scope in scopes)
            await scope.InsertAsync(connection, cancellationToken);

        await DhcpCommands.InsertDhcpImportAsync(connection, DateTimeOffset.UtcNow, cancellationToken)
            .ExecuteAsync(cancellationToken);

        await transaction.CommitAsync(cancellationToken);
    }

    public static InvalidDataException Damaged(string what) =>
        new("porter.db's DHCP scopes are damaged: " + what + ". The server won't start on them; restore porter.db.");

    private async Task InsertAsync(SqliteConnection c, CancellationToken ct)
    {
        DhcpScopeRow row = Scope;
        long scopeId = await DhcpCommands.InsertDhcpScopeAsync(
            c,
            row.Name,
            row.Enabled,
            row.StartingAddress,
            row.EndingAddress,
            row.SubnetMask,
            row.LeaseTimeDays,
            row.LeaseTimeHours,
            row.LeaseTimeMinutes,
            row.OfferDelayMs,
            row.PingCheckEnabled,
            row.PingCheckTimeoutMs,
            row.PingCheckRetries,
            row.DomainName,
            row.DnsUpdates,
            row.DnsOverwriteForDynamicLease,
            row.DnsTtl,
            row.ServerAddress,
            row.ServerHostName,
            row.BootFileName,
            row.RouterAddress,
            row.UseThisDnsServer,
            row.AllowOnlyReservedLeases,
            row.BlockLocallyAdministeredMacAddresses,
            row.IgnoreClientIdentifierOption,
            ct
        ).FirstAsync(ct);

        foreach (DhcpScopeAddressRow address in Addresses)
        {
            await DhcpCommands.InsertDhcpScopeAddressAsync(
                c,
                scopeId,
                address.List,
                address.Position,
                address.Address,
                ct
            ).ExecuteAsync(ct);
        }

        foreach (DhcpScopeNameRow name in Names)
        {
            await DhcpCommands.InsertDhcpScopeNameAsync(c, scopeId, name.List, name.Position, name.Name, ct)
                .ExecuteAsync(ct);
        }

        foreach (DhcpScopeStaticRouteRow route in StaticRoutes)
        {
            await DhcpCommands.InsertDhcpScopeStaticRouteAsync(
                c,
                scopeId,
                route.Position,
                route.Destination,
                route.SubnetMask,
                route.Router,
                ct
            ).ExecuteAsync(ct);
        }

        foreach (DhcpScopeVendorInfoRow info in VendorInfo)
        {
            await DhcpCommands.InsertDhcpScopeVendorInfoAsync(
                c,
                scopeId,
                info.Position,
                info.VendorClassIdentifier,
                info.Information,
                ct
            ).ExecuteAsync(ct);
        }

        foreach (DhcpScopeOptionRow option in Options)
        {
            await DhcpCommands.InsertDhcpScopeOptionAsync(c, scopeId, option.Position, option.Code, option.Value, ct)
                .ExecuteAsync(ct);
        }

        foreach (DhcpScopeExclusionRow exclusion in Exclusions)
        {
            await DhcpCommands.InsertDhcpScopeExclusionAsync(
                c,
                scopeId,
                exclusion.Position,
                exclusion.StartingAddress,
                exclusion.EndingAddress,
                ct
            ).ExecuteAsync(ct);
        }

        foreach (DhcpLeaseRow lease in Leases)
        {
            await DhcpCommands.InsertDhcpLeaseAsync(
                c,
                scopeId,
                lease.Reservation,
                lease.ClientIdentifierType,
                lease.ClientIdentifier,
                lease.Type,
                lease.HostName,
                lease.HardwareAddress,
                lease.Address,
                lease.Comments,
                lease.ObtainedAt,
                lease.ExpiresAt,
                ct
            ).ExecuteAsync(ct);
        }

        foreach (DhcpDeclinedAddressRow declined in DeclinedAddresses)
        {
            await DhcpCommands.InsertDhcpDeclinedAddressAsync(c, scopeId, declined.Address, declined.ReturnsAt, ct)
                .ExecuteAsync(ct);
        }
    }
}
