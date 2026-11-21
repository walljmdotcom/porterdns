#nullable enable

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using DnsServerCore.Devices;
using DnsServerCore.Dhcp;
using DnsServerCore.Dhcp.Options;
using TechnitiumLibrary.Net;

namespace DnsServerCore.Api;

internal sealed record DhcpRangeBody(string? FirstAddress, string? LastAddress);

internal sealed record DhcpPingCheckBody(bool? Enabled, int? TimeoutMs, int? Retries);

internal sealed record DhcpReservationBody(string? Mac, string? Address, string? Hostname, string? Comment);

/// <param name="Destination">A network, such as 10.0.0.0/8.</param>
internal sealed record DhcpStaticRouteBody(string? Destination, string? Router);

/// <param name="Information">Hex.</param>
internal sealed record DhcpVendorInfoBody(string? Identifier, string? Information);

/// <param name="Value">Hex.</param>
internal sealed record DhcpCustomOptionBody(int? Code, string? Value);

/// <summary>A whole scope, as created and replaced. Every field is required; nullable text may be null.</summary>
/// <param name="DnsServers">Ignored while <paramref name="UseThisServer"/> is true.</param>
/// <param name="BootServerAddress">The next server a booting client asks (siaddr).</param>
/// <param name="BootServerName">The boot server's host name (sname).</param>
internal sealed record DhcpScopeRequest(
    string? Name,
    string? FirstAddress,
    string? LastAddress,
    string? SubnetMask,
    string? Router,
    IReadOnlyList<DhcpRangeBody?>? Exclusions,
    long? LeaseSeconds,
    int? OfferDelayMs,
    DhcpPingCheckBody? PingCheck,
    bool? UseThisServer,
    IReadOnlyList<string?>? DnsServers,
    string? DomainName,
    IReadOnlyList<string?>? SearchDomains,
    IReadOnlyList<string?>? NtpServers,
    IReadOnlyList<string?>? NtpServerNames,
    bool? AddToZone,
    long? AddToZoneTtl,
    bool? AddToZoneOverwrite,
    bool? ReservedOnly,
    IReadOnlyList<DhcpReservationBody?>? Reservations,
    IReadOnlyList<DhcpStaticRouteBody?>? StaticRoutes,
    string? BootServerAddress,
    string? BootServerName,
    string? BootFile,
    IReadOnlyList<string?>? TftpServers,
    IReadOnlyList<string?>? WinsServers,
    IReadOnlyList<string?>? CapwapControllers,
    IReadOnlyList<DhcpVendorInfoBody?>? VendorInfo,
    IReadOnlyList<DhcpCustomOptionBody?>? CustomOptions,
    bool? BlockLocallyAdministeredMacs,
    bool? IgnoreClientIdentifier
);

internal sealed record DhcpRangeResponse(string FirstAddress, string LastAddress);

internal sealed record DhcpPingCheckResponse(bool Enabled, int TimeoutMs, int Retries);

internal sealed record DhcpReservationResponse(string Mac, string Address, string? Hostname, string? Comment);

internal sealed record DhcpStaticRouteResponse(string Destination, string Router);

internal sealed record DhcpVendorInfoResponse(string Identifier, string Information);

internal sealed record DhcpCustomOptionResponse(int Code, string Value);

/// <param name="InterfaceAddress">
/// The address the scope listens on while enabled: one in its network, or 0.0.0.0 for relayed requests only. Null
/// while disabled.
/// </param>
/// <param name="DnsServers">With <paramref name="UseThisServer"/>, the address of this server that clients get.</param>
internal sealed record DhcpScopeResponse(
    string Name,
    bool Enabled,
    string? InterfaceAddress,
    string FirstAddress,
    string LastAddress,
    string SubnetMask,
    string? Router,
    IReadOnlyList<DhcpRangeResponse> Exclusions,
    long LeaseSeconds,
    int OfferDelayMs,
    DhcpPingCheckResponse PingCheck,
    bool UseThisServer,
    IReadOnlyList<string> DnsServers,
    string? DomainName,
    IReadOnlyList<string> SearchDomains,
    IReadOnlyList<string> NtpServers,
    IReadOnlyList<string> NtpServerNames,
    bool AddToZone,
    long AddToZoneTtl,
    bool AddToZoneOverwrite,
    bool ReservedOnly,
    IReadOnlyList<DhcpReservationResponse> Reservations,
    IReadOnlyList<DhcpStaticRouteResponse> StaticRoutes,
    string? BootServerAddress,
    string? BootServerName,
    string? BootFile,
    IReadOnlyList<string> TftpServers,
    IReadOnlyList<string> WinsServers,
    IReadOnlyList<string> CapwapControllers,
    IReadOnlyList<DhcpVendorInfoResponse> VendorInfo,
    IReadOnlyList<DhcpCustomOptionResponse> CustomOptions,
    bool BlockLocallyAdministeredMacs,
    bool IgnoreClientIdentifier
);

/// <param name="Dynamic">Addresses held by unexpired dynamic leases.</param>
/// <param name="Reserved">Addresses reserved for a device, or held by a reserved lease.</param>
/// <param name="Excluded">Addresses in the range that exclusions cover.</param>
/// <param name="Free">The rest of the range.</param>
internal sealed record DhcpScopeCounts(long Dynamic, long Reserved, long Excluded, long Free);

internal sealed record DhcpScopeSummaryResponse(
    string Name,
    bool Enabled,
    string FirstAddress,
    string LastAddress,
    string? Router,
    long LeaseSeconds,
    bool AddToZone,
    string? DomainName,
    DhcpScopeCounts Counts
);

/// <param name="DeviceId">The device with this MAC, or null when the device registry hasn't seen it.</param>
internal sealed record DhcpLeaseResponse(
    string Scope,
    string Address,
    string Mac,
    string? Hostname,
    ApiLeaseType Type,
    DateTime ExpiresAt,
    string? DeviceId
);

/// <param name="Mac">The device's MAC; give this or <paramref name="DeviceId"/>.</param>
/// <param name="Address">Null takes the address the MAC's lease in the scope holds.</param>
internal sealed record DhcpReservationRequest(
    string? Mac,
    string? DeviceId,
    string? Address,
    string? Hostname,
    string? Comment
);

internal sealed record DhcpReservationChangeRequest(string? Address, string? Hostname, string? Comment);

/// <param name="ReturnsAt">When the address goes back into the pool.</param>
internal sealed record DhcpDeclinedAddressResponse(string Address, DateTime ReturnsAt);

internal sealed record DhcpReservation(MacAddress Mac, IPAddress Address, string? Hostname, string? Comment)
{
    public Lease ToLease() =>
        new(LeaseType.Reserved, Hostname, DhcpMessageHardwareAddressType.Ethernet, Mac.ToBytes(), Address, Comment);
}

/// <summary>A scope body that passed every check, in the engine's types.</summary>
internal sealed record DhcpScopeSettings(
    string Name,
    IPAddress FirstAddress,
    IPAddress LastAddress,
    IPAddress SubnetMask,
    IPAddress? Router,
    IReadOnlyList<Exclusion> Exclusions,
    uint LeaseSeconds,
    ushort OfferDelayMs,
    bool PingCheckEnabled,
    ushort PingCheckTimeoutMs,
    byte PingCheckRetries,
    bool UseThisServer,
    IReadOnlyList<IPAddress> DnsServers,
    string? DomainName,
    IReadOnlyList<string> SearchDomains,
    IReadOnlyList<IPAddress> NtpServers,
    IReadOnlyList<string> NtpServerNames,
    bool AddToZone,
    uint AddToZoneTtl,
    bool AddToZoneOverwrite,
    bool ReservedOnly,
    IReadOnlyList<DhcpReservation> Reservations,
    IReadOnlyList<ClasslessStaticRouteOption.Route> StaticRoutes,
    IPAddress? BootServerAddress,
    string? BootServerName,
    string? BootFile,
    IReadOnlyList<IPAddress> TftpServers,
    IReadOnlyList<IPAddress> WinsServers,
    IReadOnlyList<IPAddress> CapwapControllers,
    IReadOnlyDictionary<string, VendorSpecificInformationOption> VendorInfo,
    IReadOnlyList<DhcpOption> CustomOptions,
    bool BlockLocallyAdministeredMacs,
    bool IgnoreClientIdentifier
);

/// <summary>
/// Checks scope bodies against what DHCP needs and what the scope file can hold, writes checked settings to a scope,
/// and describes scopes. The file stores each list's length in one byte and each text in at most 255 UTF-8 bytes.
/// </summary>
internal static class DhcpScopes
{
    public const int MaxNameLength = 64;
    public const long MaxLeaseSeconds = (999 * 86400) + (23 * 3600) + (59 * 60);

    /// <summary>The scope file marks "use this server" with a DNS server count of 255.</summary>
    public const int MaxDnsServers = 254;

    /// <summary>The longest value one DHCP option carries.</summary>
    public const int MaxOptionBytes = 255;

    private const int MaxBootServerName = 63;
    private const int MaxBootFile = 127;
    private const string Ipv4Message = "Enter an IPv4 address, such as 192.168.1.10.";
    private const string ForbiddenNameChars = "/\\:*?\"<>|";

    /// <summary>
    /// Why a name can't name a scope, or null. Scope files are named after their scope, so the name must be a file
    /// name on every system.
    /// </summary>
    public static string? NameProblem(string name)
    {
        if (name.Length == 0)
            return FieldErrors.Required;

        if (name.Length > MaxNameLength)
            return "Use at most " + MaxNameLength + " characters.";

        if ((name[0] is ' ' or '.') || (name[^1] is ' ' or '.'))
            return "A name can't start or end with a space or a dot.";

        if (name.Any(static c => char.IsControl(c) || ForbiddenNameChars.Contains(c, StringComparison.Ordinal)))
            return "A name can't hold control characters or any of / \\ : * ? \" < > |.";

        return null;
    }

    /// <param name="checkName">Whether the name is new, so must pass <see cref="NameProblem"/>.</param>
    public static DhcpScopeSettings? Read(DhcpScopeRequest body, bool checkName, FieldErrors errors)
    {
        string name = body.Name ?? "";
        if (body.Name is null)
            errors.Add("name", FieldErrors.Required);
        else if (checkName && (NameProblem(name) is string problem))
            errors.Add("name", problem);

        IPAddress? first = Address(body.FirstAddress, "firstAddress", errors, required: true);
        IPAddress? last = Address(body.LastAddress, "lastAddress", errors, required: true);
        IPAddress? mask = Mask(body.SubnetMask, errors);
        IPAddress? router = Address(body.Router, "router", errors, required: false);

        (IPAddress First, IPAddress Last)? range = null;
        if ((first is not null) && (last is not null) && (mask is not null)
            && CheckRange(first, last, mask, router, errors))
        {
            range = (first, last);
        }

        List<Exclusion> exclusions = ReadExclusions(body.Exclusions, range, errors);

        long leaseSeconds = errors.Number(body.LeaseSeconds, "leaseSeconds", 60, MaxLeaseSeconds);
        if (!errors.Has("leaseSeconds") && (leaseSeconds % 60 != 0))
            errors.Add("leaseSeconds", "Must be a whole number of minutes.");

        int offerDelayMs = errors.Number(body.OfferDelayMs, "offerDelayMs", 0, ushort.MaxValue);

        bool pingEnabled = false;
        int pingTimeoutMs = 0;
        int pingRetries = 0;
        if (body.PingCheck is DhcpPingCheckBody ping)
        {
            pingEnabled = errors.Flag(ping.Enabled, "pingCheck.enabled");
            pingTimeoutMs = errors.Number(ping.TimeoutMs, "pingCheck.timeoutMs", 1, ushort.MaxValue);
            pingRetries = errors.Number(ping.Retries, "pingCheck.retries", 1, byte.MaxValue);
        }
        else
        {
            errors.Add("pingCheck", FieldErrors.Required);
        }

        bool useThisServer = errors.Flag(body.UseThisServer, "useThisServer");
        List<IPAddress> dnsServers = [];
        if (!useThisServer)
        {
            dnsServers = Addresses(body.DnsServers, "dnsServers", errors);
            if (dnsServers.Count > MaxDnsServers)
                errors.Add("dnsServers", "List at most " + MaxDnsServers + " servers.");
        }

        string? domainName = DomainName(body.DomainName, "domainName", errors);
        List<string> searchDomains = DomainNames(body.SearchDomains, "searchDomains", errors);
        List<IPAddress> ntpServers = Addresses(body.NtpServers, "ntpServers", errors);
        List<string> ntpServerNames = DomainNames(body.NtpServerNames, "ntpServerNames", errors);

        bool addToZone = errors.Flag(body.AddToZone, "addToZone");
        uint addToZoneTtl = errors.Ttl(body.AddToZoneTtl, "addToZoneTtl");
        bool addToZoneOverwrite = errors.Flag(body.AddToZoneOverwrite, "addToZoneOverwrite");
        bool reservedOnly = errors.Flag(body.ReservedOnly, "reservedOnly");

        List<DhcpReservation> reservations = ReadReservations(
            body.Reservations,
            range is (IPAddress rangeFirst, IPAddress rangeLast) ? (rangeFirst, rangeLast, exclusions) : null,
            errors
        );

        List<ClasslessStaticRouteOption.Route> staticRoutes = ReadStaticRoutes(body.StaticRoutes, errors);
        IPAddress? bootServerAddress = Address(body.BootServerAddress, "bootServerAddress", errors, required: false);
        string? bootServerName = Ascii(body.BootServerName, "bootServerName", MaxBootServerName, errors);
        string? bootFile = Ascii(body.BootFile, "bootFile", MaxBootFile, errors);
        List<IPAddress> tftpServers = Addresses(body.TftpServers, "tftpServers", errors);
        List<IPAddress> winsServers = Addresses(body.WinsServers, "winsServers", errors);
        List<IPAddress> capwapControllers = Addresses(body.CapwapControllers, "capwapControllers", errors);
        Dictionary<string, VendorSpecificInformationOption> vendorInfo = ReadVendorInfo(body.VendorInfo, errors);
        List<DhcpOption> customOptions = ReadCustomOptions(body.CustomOptions, errors);

        bool blockLocal = errors.Flag(body.BlockLocallyAdministeredMacs, "blockLocallyAdministeredMacs");
        bool ignoreClientIdentifier = errors.Flag(body.IgnoreClientIdentifier, "ignoreClientIdentifier");

        if (errors.Any || (first is null) || (last is null) || (mask is null))
            return null;

        return new DhcpScopeSettings(
            name,
            first,
            last,
            mask,
            router,
            exclusions,
            (uint)leaseSeconds,
            (ushort)offerDelayMs,
            pingEnabled,
            (ushort)pingTimeoutMs,
            (byte)pingRetries,
            useThisServer,
            dnsServers,
            domainName,
            searchDomains,
            ntpServers,
            ntpServerNames,
            addToZone,
            addToZoneTtl,
            addToZoneOverwrite,
            reservedOnly,
            reservations,
            staticRoutes,
            bootServerAddress,
            bootServerName,
            bootFile,
            tftpServers,
            winsServers,
            capwapControllers,
            vendorInfo,
            customOptions,
            blockLocal,
            ignoreClientIdentifier
        );
    }

    /// <summary>Writes settings that passed <see cref="Read"/> to a scope. No engine setter refuses them.</summary>
    public static void Apply(Scope scope, DhcpScopeSettings settings)
    {
        scope.ChangeNetwork(settings.FirstAddress, settings.LastAddress, settings.SubnetMask);
        scope.RouterAddress = settings.Router;
        scope.Exclusions = settings.Exclusions.Count == 0 ? null : settings.Exclusions;

        uint lease = settings.LeaseSeconds;
        scope.LeaseTimeDays = (ushort)(lease / 86400);
        scope.LeaseTimeHours = (byte)(lease % 86400 / 3600);
        scope.LeaseTimeMinutes = (byte)(lease % 3600 / 60);
        scope.OfferDelayTime = settings.OfferDelayMs;

        scope.PingCheckEnabled = settings.PingCheckEnabled;
        scope.PingCheckTimeout = settings.PingCheckTimeoutMs;
        scope.PingCheckRetries = settings.PingCheckRetries;

        if (settings.UseThisServer)
        {
            scope.UseThisDnsServer = true;
        }
        else
        {
            scope.UseThisDnsServer = false;
            scope.DnsServers = OrNull(settings.DnsServers);
        }

        scope.DomainName = settings.DomainName;
        scope.DomainSearchList = OrNull(settings.SearchDomains);
        scope.NtpServers = OrNull(settings.NtpServers);
        scope.NtpServerDomainNames = OrNull(settings.NtpServerNames);
        scope.DnsUpdates = settings.AddToZone;
        scope.DnsTtl = settings.AddToZoneTtl;
        scope.DnsOverwriteForDynamicLease = settings.AddToZoneOverwrite;
        scope.AllowOnlyReservedLeases = settings.ReservedOnly;
        scope.ReservedLeases = [.. settings.Reservations.Select(static reservation => reservation.ToLease())];
        scope.StaticRoutes = OrNull(settings.StaticRoutes);
        scope.ServerAddress = settings.BootServerAddress;
        scope.ServerHostName = settings.BootServerName;
        scope.BootFileName = settings.BootFile;
        scope.TftpServerAddresses = OrNull(settings.TftpServers);
        scope.WinsServers = OrNull(settings.WinsServers);
        scope.CAPWAPAcIpAddresses = OrNull(settings.CapwapControllers);
        scope.VendorInfo = settings.VendorInfo.Count == 0 ? null : settings.VendorInfo;
        scope.GenericOptions = OrNull(settings.CustomOptions);
        scope.BlockLocallyAdministeredMacAddresses = settings.BlockLocallyAdministeredMacs;
        scope.IgnoreClientIdentifierOption = settings.IgnoreClientIdentifier;
    }

    public static DhcpScopeResponse Describe(Scope scope) =>
        new(
            scope.Name,
            scope.Enabled,
            scope.Enabled ? scope.InterfaceAddress?.ToString() : null,
            scope.StartingAddress.ToString(),
            scope.EndingAddress.ToString(),
            scope.SubnetMask.ToString(),
            scope.RouterAddress?.ToString(),
            [.. (scope.Exclusions ?? []).Select(static exclusion =>
                new DhcpRangeResponse(exclusion.StartingAddress.ToString(), exclusion.EndingAddress.ToString()))],
            scope.GetLeaseTime(),
            scope.OfferDelayTime,
            new DhcpPingCheckResponse(scope.PingCheckEnabled, scope.PingCheckTimeout, scope.PingCheckRetries),
            scope.UseThisDnsServer,
            Strings(scope.DnsServers),
            scope.DomainName,
            [.. scope.DomainSearchList ?? []],
            Strings(scope.NtpServers),
            [.. scope.NtpServerDomainNames ?? []],
            scope.DnsUpdates,
            scope.DnsTtl,
            scope.DnsOverwriteForDynamicLease,
            scope.AllowOnlyReservedLeases,
            [.. scope.ReservedLeases.Select(DescribeReservation)],
            [.. (scope.StaticRoutes ?? []).Select(static route =>
                new DhcpStaticRouteResponse(
                    route.Destination + "/"
                        + route.SubnetMask.GetSubnetMaskWidth().ToString(CultureInfo.InvariantCulture),
                    route.Router.ToString()
                ))],
            scope.ServerAddress?.ToString(),
            scope.ServerHostName,
            scope.BootFileName,
            Strings(scope.TftpServerAddresses),
            Strings(scope.WinsServers),
            Strings(scope.CAPWAPAcIpAddresses),
            [.. (scope.VendorInfo ?? new Dictionary<string, VendorSpecificInformationOption>()).Select(static entry =>
                new DhcpVendorInfoResponse(entry.Key, Convert.ToHexString(entry.Value.Information)))],
            [.. (scope.GenericOptions ?? []).Select(static option =>
                new DhcpCustomOptionResponse((byte)option.Code, Convert.ToHexString(option.RawValue)))],
            scope.BlockLocallyAdministeredMacAddresses,
            scope.IgnoreClientIdentifierOption
        );

    public static DhcpScopeSummaryResponse Summarize(Scope scope, DateTime now) =>
        new(
            scope.Name,
            scope.Enabled,
            scope.StartingAddress.ToString(),
            scope.EndingAddress.ToString(),
            scope.RouterAddress?.ToString(),
            scope.GetLeaseTime(),
            scope.DnsUpdates,
            scope.DomainName,
            Count(scope, now)
        );

    public static DhcpReservationResponse DescribeReservation(Lease reservation) =>
        new(
            HardwareAddress(reservation.HardwareAddress),
            reservation.Address.ToString(),
            reservation.HostName,
            reservation.Comments
        );

    /// <summary>A hardware address as /api/v1 writes MACs: uppercase hex pairs separated by colons.</summary>
    public static string HardwareAddress(byte[] address) =>
        address.Length == 6
            ? MacAddress.FromBytes(address).ToString()
            : string.Join(':', address.Select(static b => b.ToString("X2", CultureInfo.InvariantCulture)));

    /// <summary>Strict dotted-quad IPv4, so text such as 10.1 isn't read as 10.0.0.1.</summary>
    public static bool TryParseIpv4(string text, [NotNullWhen(true)] out IPAddress? address)
    {
        address = null;
        return (text.Count(static c => c == '.') == 3) && IPAddress.TryParse(text, out address)
            && (address.AddressFamily == AddressFamily.InterNetwork);
    }

    /// <summary>Why a reservation can't take this address, or null.</summary>
    public static string? ReservationAddressProblem(
        IPAddress address,
        IPAddress first,
        IPAddress last,
        IEnumerable<Exclusion>? exclusions
    )
    {
        if (!InRange(address, first, last))
            return "Must be in the scope's range, " + first + " to " + last + ".";

        foreach (Exclusion exclusion in exclusions ?? [])
        {
            if (InRange(address, exclusion.StartingAddress, exclusion.EndingAddress))
                return "Is in the excluded range " + exclusion.StartingAddress + " to " + exclusion.EndingAddress + ".";
        }

        return null;
    }

    /// <summary>A reservation's host name or comment: trimmed, null when empty.</summary>
    public static string? Text(string? value, string field, FieldErrors errors)
    {
        string text = value?.Trim() ?? "";
        if (text.Length == 0)
            return null;

        if (Encoding.UTF8.GetByteCount(text) > FieldErrors.MaxTextLength)
            errors.Add(field, "Use at most 255 bytes.");
        else if (text.Any(char.IsControl))
            errors.Add(field, "Can't hold control characters.");

        return text;
    }

    /// <summary>A MAC a reservation can name: one device's, not a group address.</summary>
    public static MacAddress? Mac(string? value, string field, FieldErrors errors)
    {
        string text = value?.Trim() ?? "";
        if (text.Length == 0)
        {
            errors.Add(field, FieldErrors.Required);
            return null;
        }

        if (!MacAddress.TryParse(text, out MacAddress mac) || mac.IsGroup)
        {
            errors.Add(field, "Enter a device's MAC, such as 3C:24:F0:12:34:56.");
            return null;
        }

        return mac;
    }

    /// <summary>An IPv4 address other than 0.0.0.0, which the scope file stores as no address.</summary>
    public static IPAddress? Address(string? value, string field, FieldErrors errors, bool required)
    {
        string text = value?.Trim() ?? "";
        if (text.Length == 0)
        {
            if (required)
                errors.Add(field, FieldErrors.Required);

            return null;
        }

        if (!TryParseIpv4(text, out IPAddress? address) || address.Equals(IPAddress.Any))
        {
            errors.Add(field, Ipv4Message);
            return null;
        }

        return address;
    }

    private static IPAddress? Mask(string? value, FieldErrors errors)
    {
        IPAddress? mask = Address(value, "subnetMask", errors, required: true);
        if (mask is null)
            return null;

        uint hostBits = ~mask.ConvertIpToNumber();
        int prefix = mask.GetSubnetMaskWidth();
        if (((hostBits & (hostBits + 1)) != 0) || (prefix > 30))
        {
            errors.Add("subnetMask", "Enter a subnet mask with room for two addresses, such as 255.255.255.0.");
            return null;
        }

        return mask;
    }

    /// <returns>Whether the range is sound, so items can be checked against it.</returns>
    private static bool CheckRange(
        IPAddress first,
        IPAddress last,
        IPAddress mask,
        IPAddress? router,
        FieldErrors errors
    )
    {
        uint firstNumber = first.ConvertIpToNumber();
        uint lastNumber = last.ConvertIpToNumber();
        uint maskNumber = mask.ConvertIpToNumber();
        uint network = firstNumber & maskNumber;
        uint broadcast = network | ~maskNumber;
        bool sound = true;

        if (firstNumber == network)
        {
            errors.Add("firstAddress", "Can't be the network's own address.");
            sound = false;
        }

        if ((lastNumber & maskNumber) != network)
        {
            errors.Add("lastAddress", "Must be in the first address's subnet.");
            sound = false;
        }
        else if (lastNumber == broadcast)
        {
            errors.Add("lastAddress", "Can't be the broadcast address.");
            sound = false;
        }
        else if (lastNumber <= firstNumber)
        {
            errors.Add("lastAddress", "Must come after the first address.");
            sound = false;
        }

        if (router is not null)
        {
            uint routerNumber = router.ConvertIpToNumber();
            if (((routerNumber & maskNumber) != network) || (routerNumber == network) || (routerNumber == broadcast))
                errors.Add("router", "Must be in the scope's subnet.");
        }

        return sound;
    }

    private static List<Exclusion> ReadExclusions(
        IReadOnlyList<DhcpRangeBody?>? values,
        (IPAddress First, IPAddress Last)? range,
        FieldErrors errors
    )
    {
        List<Exclusion> exclusions = [];
        if (!ListPresent(values, "exclusions", errors))
            return exclusions;

        for (int i = 0; i < values.Count; i++)
        {
            string field = "exclusions[" + i.ToString(CultureInfo.InvariantCulture) + "]";
            DhcpRangeBody item = values[i] ?? new DhcpRangeBody(null, null);
            IPAddress? first = Address(item.FirstAddress, field + ".firstAddress", errors, required: true);
            IPAddress? last = Address(item.LastAddress, field + ".lastAddress", errors, required: true);
            if ((first is null) || (last is null))
                continue;

            if (last.ConvertIpToNumber() < first.ConvertIpToNumber())
            {
                errors.Add(field + ".lastAddress", "Can't come before the first address.");
                continue;
            }

            if (range is (IPAddress scopeFirst, IPAddress scopeLast))
            {
                string outside = "Must be in the scope's range, " + scopeFirst + " to " + scopeLast + ".";
                bool firstIn = InRange(first, scopeFirst, scopeLast);
                bool lastIn = InRange(last, scopeFirst, scopeLast);

                if (!firstIn)
                    errors.Add(field + ".firstAddress", outside);

                if (!lastIn)
                    errors.Add(field + ".lastAddress", outside);

                if (!firstIn || !lastIn)
                    continue;
            }

            exclusions.Add(new Exclusion(first, last));
        }

        return exclusions;
    }

    private static List<DhcpReservation> ReadReservations(
        IReadOnlyList<DhcpReservationBody?>? values,
        (IPAddress First, IPAddress Last, List<Exclusion> Exclusions)? range,
        FieldErrors errors
    )
    {
        List<DhcpReservation> reservations = [];
        if (!ListPresent(values, "reservations", errors))
            return reservations;

        HashSet<MacAddress> macs = [];
        HashSet<IPAddress> addresses = [];

        for (int i = 0; i < values.Count; i++)
        {
            string field = "reservations[" + i.ToString(CultureInfo.InvariantCulture) + "]";
            DhcpReservationBody item = values[i] ?? new DhcpReservationBody(null, null, null, null);
            MacAddress? mac = Mac(item.Mac, field + ".mac", errors);
            IPAddress? address = Address(item.Address, field + ".address", errors, required: true);
            string? hostname = Text(item.Hostname, field + ".hostname", errors);
            string? comment = Text(item.Comment, field + ".comment", errors);

            if ((mac is MacAddress m) && !macs.Add(m))
                errors.Add(field + ".mac", "Another reservation has this MAC.");

            if (address is not null)
            {
                if (!addresses.Add(address))
                    errors.Add(field + ".address", "Another reservation has this address.");
                else if ((range is (IPAddress first, IPAddress last, List<Exclusion> exclusions))
                    && (ReservationAddressProblem(address, first, last, exclusions) is string problem))
                    errors.Add(field + ".address", problem);
            }

            if ((mac is MacAddress reserved) && (address is not null))
                reservations.Add(new DhcpReservation(reserved, address, hostname, comment));
        }

        return reservations;
    }

    private static List<ClasslessStaticRouteOption.Route> ReadStaticRoutes(
        IReadOnlyList<DhcpStaticRouteBody?>? values,
        FieldErrors errors
    )
    {
        List<ClasslessStaticRouteOption.Route> routes = [];
        if (!ListPresent(values, "staticRoutes", errors))
            return routes;

        for (int i = 0; i < values.Count; i++)
        {
            string field = "staticRoutes[" + i.ToString(CultureInfo.InvariantCulture) + "]";
            DhcpStaticRouteBody item = values[i] ?? new DhcpStaticRouteBody(null, null);
            (IPAddress Network, IPAddress Mask)? destination =
                Destination(item.Destination, field + ".destination", errors);
            IPAddress? router = Address(item.Router, field + ".router", errors, required: true);

            if ((destination is (IPAddress network, IPAddress mask)) && (router is not null))
                routes.Add(new ClasslessStaticRouteOption.Route(network, mask, router));
        }

        return routes;
    }

    /// <summary>A network such as 10.0.0.0/8, with no bits set past its prefix.</summary>
    private static (IPAddress Network, IPAddress Mask)? Destination(string? value, string field, FieldErrors errors)
    {
        string text = value?.Trim() ?? "";
        if (text.Length == 0)
        {
            errors.Add(field, FieldErrors.Required);
            return null;
        }

        int slash = text.IndexOf('/', StringComparison.Ordinal);
        if ((slash > 0) && TryParseIpv4(text[..slash], out IPAddress? network)
            && int.TryParse(text[(slash + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out int prefix)
            && (prefix <= 32))
        {
            IPAddress mask = IPAddressExtensions.GetSubnetMask(prefix);
            uint networkNumber = network.ConvertIpToNumber();
            if ((networkNumber & mask.ConvertIpToNumber()) == networkNumber)
                return (network, mask);

            errors.Add(field, "Has address bits past the prefix; use the network's own address.");
            return null;
        }

        errors.Add(field, "Enter a network, such as 10.0.0.0/8.");
        return null;
    }

    private static Dictionary<string, VendorSpecificInformationOption> ReadVendorInfo(
        IReadOnlyList<DhcpVendorInfoBody?>? values,
        FieldErrors errors
    )
    {
        Dictionary<string, VendorSpecificInformationOption> vendorInfo = new(StringComparer.Ordinal);
        if (!ListPresent(values, "vendorInfo", errors))
            return vendorInfo;

        for (int i = 0; i < values.Count; i++)
        {
            string field = "vendorInfo[" + i.ToString(CultureInfo.InvariantCulture) + "]";
            DhcpVendorInfoBody item = values[i] ?? new DhcpVendorInfoBody(null, null);
            string identifier = item.Identifier ?? "";
            byte[]? information = Hex(item.Information, field + ".information", errors);

            if (identifier.Length == 0)
                errors.Add(field + ".identifier", FieldErrors.Required);
            else if (Encoding.UTF8.GetByteCount(identifier) > FieldErrors.MaxTextLength)
                errors.Add(field + ".identifier", "Use at most 255 bytes.");
            else if (vendorInfo.ContainsKey(identifier))
                errors.Add(field + ".identifier", "Another entry has this identifier.");
            else if (information is not null)
                vendorInfo.Add(identifier, new VendorSpecificInformationOption(information));
        }

        return vendorInfo;
    }

    private static List<DhcpOption> ReadCustomOptions(IReadOnlyList<DhcpCustomOptionBody?>? values, FieldErrors errors)
    {
        List<DhcpOption> options = [];
        if (!ListPresent(values, "customOptions", errors))
            return options;

        for (int i = 0; i < values.Count; i++)
        {
            string field = "customOptions[" + i.ToString(CultureInfo.InvariantCulture) + "]";
            DhcpCustomOptionBody item = values[i] ?? new DhcpCustomOptionBody(null, null);
            int code = errors.Number(item.Code, field + ".code", 1, 254);
            byte[]? value = Hex(item.Value, field + ".value", errors);

            if (!errors.Has(field + ".code") && (value is not null))
                options.Add(new DhcpOption((DhcpOptionCode)code, value));
        }

        return options;
    }

    /// <summary>Hex digits, two per byte, at most <see cref="MaxOptionBytes"/> bytes.</summary>
    private static byte[]? Hex(string? value, string field, FieldErrors errors)
    {
        if (value is null)
        {
            errors.Add(field, FieldErrors.Required);
            return null;
        }

        string text = value.Trim();
        byte[] bytes = new byte[text.Length / 2];
        if ((text.Length % 2 != 0)
            || (Convert.FromHexString(text, bytes, out _, out _) != OperationStatus.Done))
        {
            errors.Add(field, "Enter hex digits, two per byte, such as 0A1B.");
            return null;
        }

        if (bytes.Length > MaxOptionBytes)
        {
            errors.Add(field, "Use at most " + MaxOptionBytes + " bytes.");
            return null;
        }

        return bytes;
    }

    /// <summary>Printable ASCII that fits its fixed field in a DHCP message; null when empty.</summary>
    private static string? Ascii(string? value, string field, int maxLength, FieldErrors errors)
    {
        string text = value?.Trim() ?? "";
        if (text.Length == 0)
            return null;

        if ((text.Length > maxLength) || !text.All(static c => c is >= ' ' and <= '~'))
            errors.Add(field, "Use at most " + maxLength + " printable ASCII characters.");

        return text;
    }

    private static List<IPAddress> Addresses(IReadOnlyList<string?>? values, string field, FieldErrors errors) =>
        errors.List<IPAddress>(values, field, TryParseIpv4, "isn't an IPv4 address.");

    private static List<string> DomainNames(IReadOnlyList<string?>? values, string field, FieldErrors errors) =>
        errors.List<string>(values, field, TryDomainName, "isn't a domain name.");

    private static string? DomainName(string? value, string field, FieldErrors errors)
    {
        string text = value?.Trim() ?? "";
        if (text.Length == 0)
            return null;

        if (!TryDomainName(text, out string? name))
        {
            errors.Add(field, "Enter a domain name, such as home.");
            return null;
        }

        return name;
    }

    private static bool TryDomainName(string text, [NotNullWhen(true)] out string? name)
    {
        name = null;
        if (!ApiDomainName.TryNormalize(text, out string normalized) || (normalized.Length == 0)
            || (normalized.Length > FieldErrors.MaxTextLength))
        {
            return false;
        }

        name = normalized;
        return true;
    }

    private static bool ListPresent<T>([NotNullWhen(true)] IReadOnlyList<T>? values, string field, FieldErrors errors)
    {
        if (values is null)
        {
            errors.Add(field, FieldErrors.Required);
            return false;
        }

        if (values.Count > FieldErrors.MaxListLength)
        {
            errors.Add(field, "List at most 255 entries.");
            return false;
        }

        return true;
    }

    private static bool InRange(IPAddress address, IPAddress first, IPAddress last)
    {
        uint number = address.ConvertIpToNumber();
        return (first.ConvertIpToNumber() <= number) && (number <= last.ConvertIpToNumber());
    }

    private static List<string> Strings(IEnumerable<IPAddress>? addresses) =>
        [.. (addresses ?? []).Select(static address => address.ToString())];

    private static T[]? OrNull<T>(IReadOnlyList<T> values) => values.Count == 0 ? null : [.. values];

    /// <summary>
    /// How the range divides: excluded addresses first, then reserved ones outside exclusions, then addresses held by
    /// unexpired dynamic leases outside both.
    /// </summary>
    private static DhcpScopeCounts Count(Scope scope, DateTime now)
    {
        uint first = scope.StartingAddress.ConvertIpToNumber();
        uint last = scope.EndingAddress.ConvertIpToNumber();
        long size = (long)last - first + 1;

        List<(uint First, uint Last)> excluded = [];
        foreach (Exclusion exclusion in scope.Exclusions ?? [])
        {
            uint start = Math.Max(first, exclusion.StartingAddress.ConvertIpToNumber());
            uint end = Math.Min(last, exclusion.EndingAddress.ConvertIpToNumber());
            if (start <= end)
                excluded.Add((start, end));
        }

        excluded.Sort();
        long excludedCount = 0;
        long coveredTo = -1;
        foreach ((uint start, uint end) in excluded)
        {
            long from = Math.Max(start, coveredTo + 1);
            if (end >= from)
            {
                excludedCount += end - from + 1;
                coveredTo = end;
            }
        }

        bool Usable(uint number) =>
            (first <= number) && (number <= last)
            && !excluded.Any(range => (range.First <= number) && (number <= range.Last));

        HashSet<uint> reserved = [];
        foreach (Lease reservation in scope.ReservedLeases)
        {
            uint number = reservation.Address.ConvertIpToNumber();
            if (Usable(number))
                reserved.Add(number);
        }

        HashSet<uint> dynamic = [];
        foreach (Lease lease in scope.Leases.Values)
        {
            if ((lease.Address is null) || (lease.LeaseExpires <= now))
                continue;

            uint number = lease.Address.ConvertIpToNumber();
            if (!Usable(number))
                continue;

            if (lease.Type == LeaseType.Reserved)
                reserved.Add(number);
            else if (lease.Type == LeaseType.Dynamic)
                dynamic.Add(number);
        }

        dynamic.ExceptWith(reserved);
        long free = Math.Max(0, size - excludedCount - reserved.Count - dynamic.Count);

        return new DhcpScopeCounts(dynamic.Count, reserved.Count, excludedCount, free);
    }
}
