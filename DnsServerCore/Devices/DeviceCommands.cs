#nullable enable

using System;
using System.Collections.Generic;
using System.Net;
using System.Net.NetworkInformation;
using System.Threading;
using DnsServerCore.Data;
using JMW.Database.Sqlite.Abstractions;
using Microsoft.Data.Sqlite;

namespace DnsServerCore.Devices;

/// <summary>A device as porter.db stores it. <paramref name="ConsoleName"/> is the name the console gave it.</summary>
internal sealed record DeviceRow(
    string Id,
    PhysicalAddress? Mac,
    string? ConsoleName,
    string? DhcpName,
    string? ReverseDnsName,
    IPAddress? ReverseDnsAddress,
    DateTimeOffset? ReverseDnsCheckedAt,
    DateTimeOffset FirstSeenAt,
    DateTimeOffset LastSeenAt
);

internal sealed record DeviceAddressRow(string DeviceId, IPAddress Address);

[CommandDatabase(DatabaseName.Porter)]
internal static partial class DeviceCommands
{
    [DatabaseCommand("Sql/SelectDevices.sql")]
    public static partial IAsyncEnumerable<DeviceRow> SelectDevicesAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken
    );

    /// <summary>Every device's addresses, each device's most recent first.</summary>
    [DatabaseCommand("Sql/SelectDeviceAddresses.sql")]
    public static partial IAsyncEnumerable<DeviceAddressRow> SelectDeviceAddressesAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken
    );

    /// <summary>Writes a device's own columns. The MAC is written only with a new row, since it never changes.</summary>
    [DatabaseCommand("Sql/UpsertDevice.sql")]
    public static partial IAsyncEnumerable<NoRows> UpsertDeviceAsync(
        SqliteConnection connection,
        string id,
        PhysicalAddress? mac,
        string? consoleName,
        string? dhcpName,
        string? reverseDnsName,
        IPAddress? reverseDnsAddress,
        DateTimeOffset? reverseDnsCheckedAt,
        DateTimeOffset firstSeenAt,
        DateTimeOffset lastSeenAt,
        CancellationToken cancellationToken
    );

    /// <summary>Deletes devices and, through the foreign key, their addresses.</summary>
    [DatabaseCommand("Sql/DeleteDevices.sql")]
    public static partial IAsyncEnumerable<NoRows> DeleteDevicesAsync(
        SqliteConnection connection,
        List<string> ids,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/DeleteDeviceAddresses.sql")]
    public static partial IAsyncEnumerable<NoRows> DeleteDeviceAddressesAsync(
        SqliteConnection connection,
        string deviceId,
        CancellationToken cancellationToken
    );

    /// <summary>Adds a device's addresses, most recent first, after <see cref="DeleteDeviceAddressesAsync"/>.</summary>
    [DatabaseCommand("Sql/InsertDeviceAddresses.sql")]
    public static partial IAsyncEnumerable<NoRows> InsertDeviceAddressesAsync(
        SqliteConnection connection,
        string deviceId,
        List<IPAddress> addresses,
        CancellationToken cancellationToken
    );
}
