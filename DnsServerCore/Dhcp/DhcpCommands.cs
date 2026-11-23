#nullable enable

using System;
using System.Collections.Generic;
using System.Net;
using System.Threading;
using DnsServerCore.Data;
using JMW.Database.Sqlite.Abstractions;
using Microsoft.Data.Sqlite;

namespace DnsServerCore.Dhcp;

internal sealed record DhcpScopeRow(
    long Id,
    string Name,
    bool Enabled,
    IPAddress StartingAddress,
    IPAddress EndingAddress,
    IPAddress SubnetMask,
    long LeaseTimeDays,
    long LeaseTimeHours,
    long LeaseTimeMinutes,
    long OfferDelayMs,
    bool PingCheckEnabled,
    long PingCheckTimeoutMs,
    long PingCheckRetries,
    string? DomainName,
    bool DnsUpdates,
    bool DnsOverwriteForDynamicLease,
    long DnsTtl,
    IPAddress? ServerAddress,
    string? ServerHostName,
    string? BootFileName,
    IPAddress? RouterAddress,
    bool UseThisDnsServer,
    bool AllowOnlyReservedLeases,
    bool BlockLocallyAdministeredMacAddresses,
    bool IgnoreClientIdentifierOption
);

/// <param name="List">dns, wins, ntp, capwap, or tftp.</param>
internal sealed record DhcpScopeAddressRow(long ScopeId, string List, long Position, IPAddress Address);

/// <param name="List">search or ntp.</param>
internal sealed record DhcpScopeNameRow(long ScopeId, string List, long Position, string Name);

internal sealed record DhcpScopeStaticRouteRow(
    long ScopeId,
    long Position,
    IPAddress Destination,
    IPAddress SubnetMask,
    IPAddress Router
);

internal sealed record DhcpScopeVendorInfoRow(
    long ScopeId,
    long Position,
    string VendorClassIdentifier,
    byte[] Information
);

/// <param name="Code">A <see cref="DhcpOptionCode"/>.</param>
internal sealed record DhcpScopeOptionRow(long ScopeId, long Position, long Code, byte[] Value);

internal sealed record DhcpScopeExclusionRow(
    long ScopeId,
    long Position,
    IPAddress StartingAddress,
    IPAddress EndingAddress
);

/// <param name="Reservation">True for a reservation, false for a lease a client holds.</param>
/// <param name="Type">A <see cref="LeaseType"/>.</param>
internal sealed record DhcpLeaseRow(
    long ScopeId,
    bool Reservation,
    long ClientIdentifierType,
    byte[] ClientIdentifier,
    long Type,
    string? HostName,
    byte[] HardwareAddress,
    IPAddress Address,
    string? Comments,
    DateTimeOffset ObtainedAt,
    DateTimeOffset ExpiresAt
);

internal sealed record DhcpDeclinedAddressRow(long ScopeId, IPAddress Address, DateTimeOffset ReturnsAt);

[CommandDatabase(DatabaseName.Porter)]
internal static partial class DhcpCommands
{
    /// <summary>When upstream's scope files were imported; no row before that.</summary>
    [DatabaseCommand("Sql/SelectDhcpImport.sql")]
    public static partial IAsyncEnumerable<DateTimeOffset> SelectDhcpImportAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken
    );

    /// <summary>Records the import. A later call changes nothing.</summary>
    [DatabaseCommand("Sql/InsertDhcpImport.sql")]
    public static partial IAsyncEnumerable<NoRows> InsertDhcpImportAsync(
        SqliteConnection connection,
        DateTimeOffset importedAt,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/SelectDhcpScopes.sql")]
    public static partial IAsyncEnumerable<DhcpScopeRow> SelectDhcpScopesAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken
    );

    /// <summary>Deletes every scope and, through the foreign keys, everything each holds.</summary>
    [DatabaseCommand("Sql/DeleteDhcpScopes.sql")]
    public static partial IAsyncEnumerable<NoRows> DeleteDhcpScopesAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken
    );

    /// <summary>Deletes the scope of that name and everything it holds.</summary>
    [DatabaseCommand("Sql/DeleteDhcpScope.sql")]
    public static partial IAsyncEnumerable<NoRows> DeleteDhcpScopeAsync(
        SqliteConnection connection,
        string name,
        CancellationToken cancellationToken
    );

    /// <returns>The new scope's id.</returns>
    [DatabaseCommand("Sql/InsertDhcpScope.sql")]
    public static partial IAsyncEnumerable<long> InsertDhcpScopeAsync(
        SqliteConnection connection,
        string name,
        bool enabled,
        IPAddress startingAddress,
        IPAddress endingAddress,
        IPAddress subnetMask,
        long leaseTimeDays,
        long leaseTimeHours,
        long leaseTimeMinutes,
        long offerDelayMs,
        bool pingCheckEnabled,
        long pingCheckTimeoutMs,
        long pingCheckRetries,
        string? domainName,
        bool dnsUpdates,
        bool dnsOverwriteForDynamicLease,
        long dnsTtl,
        IPAddress? serverAddress,
        string? serverHostName,
        string? bootFileName,
        IPAddress? routerAddress,
        bool useThisDnsServer,
        bool allowOnlyReservedLeases,
        bool blockLocallyAdministeredMacAddresses,
        bool ignoreClientIdentifierOption,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/SelectDhcpScopeAddresses.sql")]
    public static partial IAsyncEnumerable<DhcpScopeAddressRow> SelectDhcpScopeAddressesAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/InsertDhcpScopeAddress.sql")]
    public static partial IAsyncEnumerable<NoRows> InsertDhcpScopeAddressAsync(
        SqliteConnection connection,
        long scopeId,
        string list,
        long position,
        IPAddress address,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/SelectDhcpScopeNames.sql")]
    public static partial IAsyncEnumerable<DhcpScopeNameRow> SelectDhcpScopeNamesAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/InsertDhcpScopeName.sql")]
    public static partial IAsyncEnumerable<NoRows> InsertDhcpScopeNameAsync(
        SqliteConnection connection,
        long scopeId,
        string list,
        long position,
        string name,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/SelectDhcpScopeStaticRoutes.sql")]
    public static partial IAsyncEnumerable<DhcpScopeStaticRouteRow> SelectDhcpScopeStaticRoutesAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/InsertDhcpScopeStaticRoute.sql")]
    public static partial IAsyncEnumerable<NoRows> InsertDhcpScopeStaticRouteAsync(
        SqliteConnection connection,
        long scopeId,
        long position,
        IPAddress destination,
        IPAddress subnetMask,
        IPAddress router,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/SelectDhcpScopeVendorInfo.sql")]
    public static partial IAsyncEnumerable<DhcpScopeVendorInfoRow> SelectDhcpScopeVendorInfoAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/InsertDhcpScopeVendorInfo.sql")]
    public static partial IAsyncEnumerable<NoRows> InsertDhcpScopeVendorInfoAsync(
        SqliteConnection connection,
        long scopeId,
        long position,
        string vendorClassIdentifier,
        byte[] information,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/SelectDhcpScopeOptions.sql")]
    public static partial IAsyncEnumerable<DhcpScopeOptionRow> SelectDhcpScopeOptionsAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/InsertDhcpScopeOption.sql")]
    public static partial IAsyncEnumerable<NoRows> InsertDhcpScopeOptionAsync(
        SqliteConnection connection,
        long scopeId,
        long position,
        long code,
        byte[] value,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/SelectDhcpScopeExclusions.sql")]
    public static partial IAsyncEnumerable<DhcpScopeExclusionRow> SelectDhcpScopeExclusionsAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/InsertDhcpScopeExclusion.sql")]
    public static partial IAsyncEnumerable<NoRows> InsertDhcpScopeExclusionAsync(
        SqliteConnection connection,
        long scopeId,
        long position,
        IPAddress startingAddress,
        IPAddress endingAddress,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/SelectDhcpLeases.sql")]
    public static partial IAsyncEnumerable<DhcpLeaseRow> SelectDhcpLeasesAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/InsertDhcpLease.sql")]
    public static partial IAsyncEnumerable<NoRows> InsertDhcpLeaseAsync(
        SqliteConnection connection,
        long scopeId,
        bool reservation,
        long clientIdentifierType,
        byte[] clientIdentifier,
        long type,
        string? hostName,
        byte[] hardwareAddress,
        IPAddress address,
        string? comments,
        DateTimeOffset obtainedAt,
        DateTimeOffset expiresAt,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/SelectDhcpDeclinedAddresses.sql")]
    public static partial IAsyncEnumerable<DhcpDeclinedAddressRow> SelectDhcpDeclinedAddressesAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/InsertDhcpDeclinedAddress.sql")]
    public static partial IAsyncEnumerable<NoRows> InsertDhcpDeclinedAddressAsync(
        SqliteConnection connection,
        long scopeId,
        IPAddress address,
        DateTimeOffset returnsAt,
        CancellationToken cancellationToken
    );
}
