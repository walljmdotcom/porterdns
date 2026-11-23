#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Numerics;
using DnsServerCore.Data;
using DnsServerCore.Dhcp.Options;
using DnsServerCore.Settings;

namespace DnsServerCore.Dhcp;

/// <summary>A scope's form in porter.db: everything the scope file held, and the addresses clients declined.</summary>
public sealed partial class Scope
{
    /// <summary>The scope porter.db holds, turned on or off as it was but not yet listening.</summary>
    /// <exception cref="InvalidDataException">A stored value is out of range or not one the server knows.</exception>
    /// <exception cref="ArgumentException">The stored range or subnet mask isn't one a scope can have.</exception>
    internal Scope(StoredScope stored, LogManager log, DhcpServer dhcpServer)
    {
        _log = log;
        _dhcpServer = dhcpServer;

        DhcpScopeRow row = stored.Scope;
        _name = row.Name;
        _enabled = row.Enabled;

        ChangeNetwork(row.StartingAddress, row.EndingAddress, row.SubnetMask);

        _leaseTimeDays = Number<ushort>(row.LeaseTimeDays, "lease time in days");
        _leaseTimeHours = Number<byte>(row.LeaseTimeHours, "lease time in hours");
        _leaseTimeMinutes = Number<byte>(row.LeaseTimeMinutes, "lease time in minutes");
        _offerDelayTime = Number<ushort>(row.OfferDelayMs, "offer delay");

        _pingCheckEnabled = row.PingCheckEnabled;
        _pingCheckTimeout = Number<ushort>(row.PingCheckTimeoutMs, "ping check timeout");
        _pingCheckRetries = Number<byte>(row.PingCheckRetries, "ping check retries");

        _domainName = row.DomainName;
        _domainSearchList = NoneAsNull(NamesOf(stored, StoredScope.SearchList));
        _dnsUpdates = row.DnsUpdates;
        _dnsOverwriteForDynamicLease = row.DnsOverwriteForDynamicLease;
        _dnsTtl = Number<uint>(row.DnsTtl, "DNS TTL");

        _serverAddress = row.ServerAddress;
        _serverHostName = row.ServerHostName;
        _bootFileName = row.BootFileName;
        _routerAddress = row.RouterAddress;

        _useThisDnsServer = row.UseThisDnsServer;
        if (_useThisDnsServer)
            FindThisDnsServerAddress();
        else
            _dnsServers = NoneAsNull(AddressesOf(stored, StoredScope.DnsList));

        _winsServers = NoneAsNull(AddressesOf(stored, StoredScope.WinsList));
        _ntpServers = NoneAsNull(AddressesOf(stored, StoredScope.NtpList));
        _ntpServerDomainNames = NoneAsNull(NamesOf(stored, StoredScope.NtpList));
        _capwapAcIpAddresses = NoneAsNull(AddressesOf(stored, StoredScope.CapwapList));
        _tftpServerAddreses = NoneAsNull(AddressesOf(stored, StoredScope.TftpList));

        _staticRoutes = NoneAsNull(stored.StaticRoutes.Select(
            static route => new ClasslessStaticRouteOption.Route(route.Destination, route.SubnetMask, route.Router)
        ));

        if (stored.VendorInfo.Count > 0)
        {
            Dictionary<string, VendorSpecificInformationOption> vendorInfo = new(stored.VendorInfo.Count);
            foreach (DhcpScopeVendorInfoRow info in stored.VendorInfo)
                vendorInfo.Add(info.VendorClassIdentifier, new VendorSpecificInformationOption(info.Information));

            _vendorInfo = vendorInfo;
        }

        _genericOptions = NoneAsNull(stored.Options.Select(
            static option => new DhcpOption((DhcpOptionCode)Number<byte>(option.Code, "option code"), option.Value)
        ));

        _exclusions = NoneAsNull(stored.Exclusions.Select(
            static exclusion => new Exclusion(exclusion.StartingAddress, exclusion.EndingAddress)
        ));

        _allowOnlyReservedLeases = row.AllowOnlyReservedLeases;
        _blockLocallyAdministeredMacAddresses = row.BlockLocallyAdministeredMacAddresses;
        _ignoreClientIdentifierOption = row.IgnoreClientIdentifierOption;

        foreach (DhcpLeaseRow leaseRow in stored.Leases)
        {
            Lease lease = new(
                StoredSettings.Enum<LeaseType>(leaseRow.Type, "lease type"),
                new ClientIdentifierOption(
                    Number<byte>(leaseRow.ClientIdentifierType, "client identifier type"),
                    leaseRow.ClientIdentifier
                ),
                leaseRow.HostName,
                leaseRow.HardwareAddress,
                leaseRow.Address,
                leaseRow.Comments,
                leaseRow.ObtainedAt.UtcDateTime,
                leaseRow.ExpiresAt.UtcDateTime
            );

            (leaseRow.Reservation ? _reservedLeases : _leases).TryAdd(lease.ClientIdentifier, lease);
        }

        foreach (DhcpDeclinedAddressRow declined in stored.DeclinedAddresses)
            _declinedAddresses[declined.Address] = declined.ReturnsAt.UtcDateTime;
    }

    /// <summary>The scope as it stands in memory, in porter.db's rows.</summary>
    internal StoredScope Capture()
    {
        DhcpScopeRow row = new(
            0,
            _name,
            _enabled,
            _startingAddress,
            _endingAddress,
            _subnetMask,
            _leaseTimeDays,
            _leaseTimeHours,
            _leaseTimeMinutes,
            _offerDelayTime,
            _pingCheckEnabled,
            _pingCheckTimeout,
            _pingCheckRetries,
            string.IsNullOrWhiteSpace(_domainName) ? null : _domainName,
            _dnsUpdates,
            _dnsOverwriteForDynamicLease,
            _dnsTtl,
            _serverAddress,
            string.IsNullOrEmpty(_serverHostName) ? null : _serverHostName,
            string.IsNullOrEmpty(_bootFileName) ? null : _bootFileName,
            _routerAddress,
            _useThisDnsServer,
            _allowOnlyReservedLeases,
            _blockLocallyAdministeredMacAddresses,
            _ignoreClientIdentifierOption
        );

        // With "use this DNS server" on, the DNS servers are the server's own address, found again at each load.
        List<DhcpScopeAddressRow> addresses =
        [
            .. AddressRows(StoredScope.DnsList, _useThisDnsServer ? null : _dnsServers),
            .. AddressRows(StoredScope.WinsList, _winsServers),
            .. AddressRows(StoredScope.NtpList, _ntpServers),
            .. AddressRows(StoredScope.CapwapList, _capwapAcIpAddresses),
            .. AddressRows(StoredScope.TftpList, _tftpServerAddreses),
        ];

        List<DhcpScopeNameRow> names =
        [
            .. NameRows(StoredScope.SearchList, _domainSearchList),
            .. NameRows(StoredScope.NtpList, _ntpServerDomainNames),
        ];

        return new StoredScope(
            row,
            addresses,
            names,
            [
                .. (_staticRoutes ?? []).Select(
                    static (route, position) => new DhcpScopeStaticRouteRow(
                        0,
                        position,
                        route.Destination,
                        route.SubnetMask,
                        route.Router
                    )
                ),
            ],
            [
                .. (_vendorInfo ?? new Dictionary<string, VendorSpecificInformationOption>()).Select(
                    static (info, position) => new DhcpScopeVendorInfoRow(0, position, info.Key, info.Value.Information)
                ),
            ],
            [
                .. (_genericOptions ?? []).Select(
                    static (option, position) => new DhcpScopeOptionRow(0, position, (long)option.Code, option.RawValue)
                ),
            ],
            [
                .. (_exclusions ?? []).Select(
                    static (exclusion, position) => new DhcpScopeExclusionRow(
                        0,
                        position,
                        exclusion.StartingAddress,
                        exclusion.EndingAddress
                    )
                ),
            ],
            [
                .. _reservedLeases.Values.Select(static lease => LeaseRow(lease, reservation: true)),
                .. _leases.Values.Select(static lease => LeaseRow(lease, reservation: false)),
            ],
            [
                .. _declinedAddresses.Select(
                    static declined => new DhcpDeclinedAddressRow(0, declined.Key, StoredTime.From(declined.Value))
                ),
            ]
        );
    }

    private static DhcpLeaseRow LeaseRow(Lease lease, bool reservation) =>
        new(
            0,
            reservation,
            lease.ClientIdentifier.Type,
            lease.ClientIdentifier.Identifier,
            (long)lease.Type,
            string.IsNullOrWhiteSpace(lease.HostName) ? null : lease.HostName,
            lease.HardwareAddress,
            lease.Address,
            string.IsNullOrWhiteSpace(lease.Comments) ? null : lease.Comments,
            StoredTime.From(lease.LeaseObtained),
            StoredTime.From(lease.LeaseExpires)
        );

    private static IEnumerable<DhcpScopeAddressRow> AddressRows(
        string list,
        IReadOnlyCollection<IPAddress>? addresses
    ) =>
        (addresses ?? []).Select((address, position) => new DhcpScopeAddressRow(0, list, position, address));

    private static IEnumerable<DhcpScopeNameRow> NameRows(string list, IReadOnlyCollection<string>? names) =>
        (names ?? []).Select((name, position) => new DhcpScopeNameRow(0, list, position, name));

    private static IEnumerable<IPAddress> AddressesOf(StoredScope stored, string list) =>
        stored.Addresses.Where(row => row.List == list).Select(static row => row.Address);

    private static IEnumerable<string> NamesOf(StoredScope stored, string list) =>
        stored.Names.Where(row => row.List == list).Select(static row => row.Name);

    /// <summary>The items, or null for none, which is how a scope holds an option it doesn't send.</summary>
    private static T[]? NoneAsNull<T>(IEnumerable<T> items)
    {
        T[] array = [.. items];
        return array.Length == 0 ? null : array;
    }

    private static T Number<T>(long value, string what) where T : INumber<T>, IMinMaxValue<T>
    {
        if ((value < long.CreateChecked(T.MinValue)) || (value > long.CreateChecked(T.MaxValue)))
            throw new InvalidDataException("its " + what + " " + value + " is out of range");

        return T.CreateChecked(value);
    }
}
