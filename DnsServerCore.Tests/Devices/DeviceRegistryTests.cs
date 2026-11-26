using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using DnsServerCore.Data;
using DnsServerCore.Devices;
using DnsServerCore.Tests.Dhcp;
using Xunit;

namespace DnsServerCore.Tests.Devices;

/// <summary>
/// How the registry merges the ARP table, DHCP leases, and the addresses queries come from into devices, and names
/// them from the web UI, the lease, or reverse DNS.
/// </summary>
public sealed class DeviceRegistryTests
{
    private const string PhoneMac = "3C:24:F0:1A:2B:3C";
    private const string LaptopMac = "70:B3:D5:12:3F:01";

    [Fact]
    public async Task ArpEntries_MakeOneDevicePerMac_WithItsAddresses()
    {
        await using Rig rig = await Rig.OpenAsync();
        rig.Arp.Set(("192.168.1.20", PhoneMac), ("192.168.1.30", LaptopMac), ("192.168.1.21", PhoneMac));

        await rig.PollAsync();

        IReadOnlyList<DeviceView> devices = rig.Registry.List(DateTime.MinValue);
        Assert.Equal(2, devices.Count);
        DeviceView phone = Assert.Single(devices, static d => d.Mac?.ToString() == PhoneMac);
        Assert.Equal(["192.168.1.21", "192.168.1.20"], phone.Addresses.Select(static a => a.ToString()));
        Assert.Equal(rig.Time.UtcNow, phone.LastSeenAt);
        Assert.DoesNotContain("3c24f0", phone.Id, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ALeaseAndAnArpEntryForOneMac_AreOneDevice_CarryingTheLease()
    {
        await using Rig rig = await Rig.OpenAsync();
        rig.Arp.Set(("192.168.1.20", PhoneMac));
        rig.Leases.Add(rig.Lease("Home", "192.168.1.20", PhoneMac, "jasons-phone", reserved: false, hoursLeft: 2));
        rig.Leases.Add(rig.Lease("Guest", "10.0.0.5", PhoneMac, "jasons-phone", reserved: true, hoursLeft: 8));

        await rig.PollAsync();

        DeviceView phone = Assert.Single(rig.Registry.List(DateTime.MinValue));
        Assert.Equal("jasons-phone", phone.Name);
        Assert.Equal(DeviceNameSource.Dhcp, phone.NameSource);
        Assert.Equal("Guest", phone.Lease?.Scope);
        Assert.True(phone.Lease?.Reserved);
        Assert.Equal(["10.0.0.5", "192.168.1.20"], phone.Addresses.Select(static a => a.ToString()).Order());
    }

    [Fact]
    public async Task AnExpiredLease_AddsNothing()
    {
        await using Rig rig = await Rig.OpenAsync();
        rig.Leases.Add(rig.Lease("Home", "192.168.1.20", PhoneMac, "old-name", reserved: false, hoursLeft: -1));

        await rig.PollAsync();

        Assert.Empty(rig.Registry.List(DateTime.MinValue));
    }

    public static TheoryData<string?, string?, string?, string?, string> Names =>
        new()
        {
            { "Kitchen iPad", "ipad", "ipad.home", "Kitchen iPad", nameof(DeviceNameSource.Web) },
            { "Kitchen iPad", null, null, "Kitchen iPad", nameof(DeviceNameSource.Web) },
            { null, "ipad", "ipad.home", "ipad", nameof(DeviceNameSource.Dhcp) },
            { null, null, "ipad.home", "ipad.home", nameof(DeviceNameSource.ReverseDns) },
            { null, "  ", "ipad.home", "ipad.home", nameof(DeviceNameSource.ReverseDns) },
            { null, null, null, null, nameof(DeviceNameSource.None) },
        };

    [Theory]
    [MemberData(nameof(Names))]
    public async Task TheName_ComesFromTheWebUiThenTheLeaseThenReverseDns(
        string? uiName,
        string? leaseName,
        string? reverseName,
        string? expected,
        string source
    )
    {
        await using Rig rig = await Rig.OpenAsync();
        rig.Arp.Set(("192.168.1.20", PhoneMac));
        rig.Leases.Add(rig.Lease("Home", "192.168.1.20", PhoneMac, leaseName, reserved: false, hoursLeft: 2));
        if (reverseName is not null)
            rig.Ptr[IPAddress.Parse("192.168.1.20")] = reverseName + ".";

        await rig.PollAsync();
        string id = Assert.Single(rig.Registry.List(DateTime.MinValue)).Id;
        if (uiName is not null)
            await rig.Registry.RenameAsync(id, uiName, CancellationToken.None);

        DeviceView? device = rig.Registry.Get(id);
        Assert.Equal(expected, device?.Name);
        Assert.Equal(source, device?.NameSource.ToString());
    }

    [Fact]
    public async Task RenamingToNull_GoesBackToTheAutomaticName_AndBothSurviveARestart()
    {
        await using Rig rig = await Rig.OpenAsync();
        rig.Arp.Set(("192.168.1.20", PhoneMac), ("192.168.1.30", LaptopMac));
        rig.Ptr[IPAddress.Parse("192.168.1.20")] = "Phone.Home.";
        await rig.PollAsync();
        string phone = rig.IdOf(PhoneMac);
        string laptop = rig.IdOf(LaptopMac);

        await rig.Registry.RenameAsync(laptop, "Work laptop", CancellationToken.None);
        await rig.Registry.RenameAsync(phone, "Phone", CancellationToken.None);
        DeviceView? reverted = await rig.Registry.RenameAsync(phone, null, CancellationToken.None);
        Assert.Equal("phone.home", reverted?.Name);
        Assert.Null(await rig.Registry.RenameAsync("no-such-id", "x", CancellationToken.None));

        DeviceRegistry reopened = await rig.ReopenAsync();

        Assert.Equal("Work laptop", reopened.Get(laptop)?.Name);
        Assert.Equal(DeviceNameSource.ReverseDns, reopened.Get(phone)?.NameSource);
        Assert.Equal(PhoneMac, reopened.Get(phone)?.Mac?.ToString());
        Assert.Equal(["192.168.1.20"], reopened.Get(phone)?.Addresses.Select(static a => a.ToString()));
    }

    [Fact]
    public async Task AQuery_MarksTheDeviceHoldingItsAddressSeen_ButAnArpEntryAloneDoesNot()
    {
        await using Rig rig = await Rig.OpenAsync();
        rig.Arp.Set(("192.168.1.20", PhoneMac));
        await rig.PollAsync();
        DateTime firstSeen = rig.Time.UtcNow;

        rig.Time.Advance(TimeSpan.FromHours(1));
        await rig.PollAsync();
        Assert.Equal(firstSeen, rig.Registry.Get(rig.IdOf(PhoneMac))?.LastSeenAt);

        rig.Time.Advance(TimeSpan.FromMinutes(5));
        rig.Registry.ObserveQuery(IPAddress.Parse("192.168.1.20"));
        DateTime queriedAt = rig.Time.UtcNow;
        rig.Time.Advance(TimeSpan.FromSeconds(30));
        await rig.PollAsync();

        Assert.Equal(queriedAt, rig.Registry.Get(rig.IdOf(PhoneMac))?.LastSeenAt);
    }

    [Fact]
    public async Task TakingALease_MarksTheDeviceSeenWhenItWasTaken()
    {
        await using Rig rig = await Rig.OpenAsync();
        rig.Arp.Set(("192.168.1.20", PhoneMac));
        await rig.PollAsync();

        rig.Time.Advance(TimeSpan.FromHours(3));
        DeviceLease lease = rig.Lease("Home", "192.168.1.20", PhoneMac, null, reserved: false, hoursLeft: 2);
        rig.Leases.Add(lease);
        rig.Time.Advance(TimeSpan.FromMinutes(1));
        await rig.PollAsync();

        Assert.Equal(lease.ObtainedAt, rig.Registry.Get(rig.IdOf(PhoneMac))?.LastSeenAt);
    }

    public static TheoryData<string, bool> QueryAddresses =>
        new()
        {
            { "192.168.50.7", true },
            { "10.20.30.40", true },
            { "172.16.0.9", true },
            { "100.64.1.1", true },
            { "::ffff:192.168.50.7", true },
            { "127.0.0.1", false },
            { "::1", false },
            { "8.8.8.8", false },
            { "fd00::1234", false },
            { "2001:db8::1", false },
        };

    [Theory]
    [MemberData(nameof(QueryAddresses))]
    public async Task AQueryFromAnAddressNoMacHolds_MakesADeviceOnlyForPrivateIPv4(string address, bool device)
    {
        await using Rig rig = await Rig.OpenAsync();

        rig.Registry.ObserveQuery(IPAddress.Parse(address));
        await rig.PollAsync();

        IReadOnlyList<DeviceView> devices = rig.Registry.List(DateTime.MinValue);
        Assert.Equal(device, devices.Count == 1);
        if (device)
        {
            Assert.Null(devices[0].Mac);
            Assert.Equal(IPAddress.Parse(address).MapToIPv4(), Assert.Single(devices[0].Addresses));
        }
    }

    [Fact]
    public async Task ADeviceKnownByAddress_MergesIntoTheMacDevice_WhenTheArpTableShowsItsMac()
    {
        await using Rig rig = await Rig.OpenAsync();
        rig.Registry.ObserveQuery(IPAddress.Parse("192.168.1.20"));
        await rig.PollAsync();
        DeviceView byAddress = Assert.Single(rig.Registry.List(DateTime.MinValue));
        await rig.Registry.RenameAsync(byAddress.Id, "Thermostat", CancellationToken.None);

        rig.Time.Advance(TimeSpan.FromMinutes(1));
        rig.Arp.Set(("192.168.1.20", PhoneMac));
        await rig.PollAsync();

        DeviceView merged = Assert.Single(rig.Registry.List(DateTime.MinValue));
        Assert.Equal(PhoneMac, merged.Mac?.ToString());
        Assert.Equal("Thermostat", merged.Name);
        Assert.Equal(byAddress.FirstSeenAt, merged.FirstSeenAt);
        Assert.Null(rig.Registry.Get(byAddress.Id));
    }

    [Fact]
    public async Task AnAddressThatMovesToAnotherMac_LeavesTheOldDevice()
    {
        await using Rig rig = await Rig.OpenAsync();
        rig.Arp.Set(("192.168.1.20", PhoneMac), ("192.168.1.21", PhoneMac));
        await rig.PollAsync();

        rig.Arp.Set(("192.168.1.20", LaptopMac));
        await rig.PollAsync();

        Assert.Equal(["192.168.1.21"], rig.AddressesOf(PhoneMac));
        Assert.Equal(["192.168.1.20"], rig.AddressesOf(LaptopMac));

        rig.Time.Advance(TimeSpan.FromMinutes(1));
        rig.Registry.ObserveQuery(IPAddress.Parse("192.168.1.20"));
        await rig.PollAsync();
        Assert.Equal(rig.Time.UtcNow, rig.Registry.Get(rig.IdOf(LaptopMac))?.LastSeenAt);
    }

    [Fact]
    public async Task List_KeepsDevicesSeenSinceTheGivenTime_MostRecentFirst()
    {
        await using Rig rig = await Rig.OpenAsync();
        rig.Arp.Set(("192.168.1.20", PhoneMac));
        await rig.PollAsync();
        DateTime phoneSeen = rig.Time.UtcNow;

        rig.Time.Advance(TimeSpan.FromDays(2));
        rig.Arp.Set(("192.168.1.30", LaptopMac));
        await rig.PollAsync();

        Assert.Equal([LaptopMac, PhoneMac], rig.Registry.List(phoneSeen).Select(static d => d.Mac?.ToString()));
        Assert.Equal([LaptopMac], rig.Registry.List(phoneSeen.AddSeconds(1)).Select(static d => d.Mac?.ToString()));
    }

    [Fact]
    public async Task ADeviceUnseenFor90Days_IsForgotten_UnlessTheWebUiNamedIt()
    {
        await using Rig rig = await Rig.OpenAsync();
        rig.Arp.Set(("192.168.1.20", PhoneMac), ("192.168.1.30", LaptopMac));
        await rig.PollAsync();
        string laptop = rig.IdOf(LaptopMac);
        string phone = rig.IdOf(PhoneMac);
        await rig.Registry.RenameAsync(laptop, "Work laptop", CancellationToken.None);
        rig.Arp.Set();

        rig.Time.Advance(DeviceRegistry.ForgetAfter);
        await rig.PollAsync();
        Assert.NotNull(rig.Registry.Get(phone));

        rig.Time.Advance(TimeSpan.FromSeconds(1));
        await rig.PollAsync();
        Assert.Null(rig.Registry.Get(phone));
        Assert.NotNull(rig.Registry.Get(laptop));
    }

    [Fact]
    public async Task ReverseDns_IsLookedUpOnce_ThenAgainAfterADayOrForANewAddress_AndRetriedAfterAFailure()
    {
        await using Rig rig = await Rig.OpenAsync();
        IPAddress first = IPAddress.Parse("192.168.1.20");
        IPAddress second = IPAddress.Parse("192.168.1.21");
        rig.Arp.Set(("192.168.1.20", PhoneMac));
        rig.FailLookups = true;

        await rig.PollAsync();
        await rig.PollAsync();
        Assert.Equal([first, first], rig.Lookups);

        rig.FailLookups = false;
        rig.Ptr[first] = "phone.home";
        await rig.PollAsync();
        await rig.PollAsync();
        Assert.Equal([first, first, first], rig.Lookups);
        Assert.Equal("phone.home", rig.Registry.Get(rig.IdOf(PhoneMac))?.Name);

        rig.Time.Advance(DeviceRegistry.ReverseDnsAge);
        await rig.PollAsync();
        Assert.Equal(4, rig.Lookups.Count);

        rig.Arp.Set(("192.168.1.21", PhoneMac));
        await rig.PollAsync();
        Assert.Equal(second, rig.Lookups.Last());
        Assert.Null(rig.Registry.Get(rig.IdOf(PhoneMac))?.Name);
    }

    [Fact]
    public async Task LeasesFromTheDhcpServer_AddTheirMacAndHostName()
    {
        await using DhcpHarness dhcp = await DhcpHarness.CreateAsync();
        await dhcp.NewScopeAsync("192.0.2.100", "192.0.2.110");
        IPAddress? address = await dhcp.LeaseAsync("3C-24-F0-1A-2B-3C", "kitchen-tablet");
        Assert.NotNull(address);

        await using Rig rig = await Rig.OpenAsync(() => DhcpLeases.Read(dhcp.Server));
        await rig.PollAsync();

        DeviceView device = Assert.Single(rig.Registry.List(DateTime.MinValue));
        Assert.Equal(PhoneMac, device.Mac?.ToString());
        Assert.StartsWith("kitchen-tablet", device.Name, StringComparison.Ordinal);
        Assert.Equal(DeviceNameSource.Dhcp, device.NameSource);
        Assert.Equal(address, Assert.Single(device.Addresses));
        Assert.Equal("Test", device.Lease?.Scope);
        Assert.False(device.Lease?.Reserved);
    }

    [Fact]
    public async Task ARestart_KeepsEveryDevice_WithItsAddressesNamesAndTimes()
    {
        await using Rig rig = await Rig.OpenAsync();
        rig.Arp.Set(("192.168.1.20", PhoneMac), ("192.168.1.21", PhoneMac), ("192.168.1.30", LaptopMac));
        rig.Leases.Add(rig.Lease("Home", "192.168.1.30", LaptopMac, "work-laptop", reserved: false, hoursLeft: 2));
        rig.Ptr[IPAddress.Parse("192.168.1.21")] = "phone.home.";
        rig.Registry.ObserveQuery(IPAddress.Parse("192.168.1.40"));
        await rig.PollAsync();
        string thermostat = Assert.Single(rig.Registry.List(DateTime.MinValue), static d => d.Mac is null).Id;
        await rig.Registry.RenameAsync(thermostat, "Thermostat", CancellationToken.None);

        rig.Time.Advance(TimeSpan.FromMinutes(1));
        rig.Arp.Set(("192.168.1.20", LaptopMac), ("192.168.1.21", PhoneMac), ("192.168.1.30", LaptopMac));
        rig.Registry.ObserveQuery(IPAddress.Parse("192.168.1.21"));
        await rig.PollAsync();
        IReadOnlyList<DeviceView> before = rig.Registry.List(DateTime.MinValue);
        int lookups = rig.Lookups.Count;

        DeviceRegistry reopened = await rig.ReopenAsync();

        Assert.Equal(before, reopened.List(DateTime.MinValue), DeviceViewComparer.Instance);
        Assert.Equal(["192.168.1.21"], rig.AddressesOf(PhoneMac));
        Assert.Equal(["192.168.1.30", "192.168.1.20"], rig.AddressesOf(LaptopMac));
        Assert.Equal("Thermostat", reopened.Get(thermostat)?.Name);

        await rig.PollAsync();
        Assert.Equal(lookups, rig.Lookups.Count);
    }

    [Fact]
    public async Task AForgottenDevice_StaysGoneAfterARestart_AndItsMacComesBackAsANewDevice()
    {
        await using Rig rig = await Rig.OpenAsync();
        rig.Arp.Set(("192.168.1.20", PhoneMac));
        await rig.PollAsync();
        string forgotten = rig.IdOf(PhoneMac);

        rig.Arp.Set();
        rig.Time.Advance(DeviceRegistry.ForgetAfter + TimeSpan.FromSeconds(1));
        await rig.PollAsync();
        DeviceRegistry reopened = await rig.ReopenAsync();
        Assert.Empty(reopened.List(DateTime.MinValue));

        rig.Arp.Set(("192.168.1.20", PhoneMac));
        await rig.PollAsync();
        reopened = await rig.ReopenAsync();

        DeviceView phone = Assert.Single(reopened.List(DateTime.MinValue));
        Assert.Equal(PhoneMac, phone.Mac?.ToString());
        Assert.NotEqual(forgotten, phone.Id);
    }

    [Fact]
    public async Task AnAddressDeviceMergedIntoAMacDevice_IsGoneAfterARestart()
    {
        await using Rig rig = await Rig.OpenAsync();
        rig.Registry.ObserveQuery(IPAddress.Parse("192.168.1.20"));
        await rig.PollAsync();
        string byAddress = Assert.Single(rig.Registry.List(DateTime.MinValue)).Id;

        rig.Arp.Set(("192.168.1.20", PhoneMac));
        await rig.PollAsync();
        DeviceRegistry reopened = await rig.ReopenAsync();

        DeviceView merged = Assert.Single(reopened.List(DateTime.MinValue));
        Assert.Equal(PhoneMac, merged.Mac?.ToString());
        Assert.Null(reopened.Get(byAddress));
    }

    /// <summary>Compares every field a restart must keep. Lease isn't stored; it's read from DHCP each time.</summary>
    private sealed class DeviceViewComparer : IEqualityComparer<DeviceView>
    {
        public static DeviceViewComparer Instance { get; } = new();

        public bool Equals(DeviceView? x, DeviceView? y) =>
            (x is not null) && (y is not null) && (x.Id == y.Id) && (x.Name == y.Name) && (x.NameSource == y.NameSource)
            && (x.Mac == y.Mac) && x.Addresses.SequenceEqual(y.Addresses) && (x.FirstSeenAt == y.FirstSeenAt)
            && (x.LastSeenAt == y.LastSeenAt);

        public int GetHashCode(DeviceView obj) => obj.Id.GetHashCode(StringComparison.Ordinal);
    }

    /// <summary>A registry over fakes and a porter.db of its own, on a clock the test moves.</summary>
    private sealed class Rig : IAsyncDisposable
    {
        private readonly LeaseReader? _leaseReader;
        private readonly List<DeviceRegistry> _registries = [];
        private DataStore? _data;

        private Rig(ConfigFolder folder, LogManager log, LeaseReader? leaseReader)
        {
            Folder = folder;
            Log = log;
            _leaseReader = leaseReader;
        }

        public ConfigFolder Folder { get; }

        public LogManager Log { get; }

        public FakeArpSource Arp { get; } = new();

        public List<DeviceLease> Leases { get; } = [];

        public ConcurrentDictionary<IPAddress, string> Ptr { get; } = new();

        public List<IPAddress> Lookups { get; } = [];

        public bool FailLookups { get; set; }

        /// <summary>Starts on a whole millisecond, since porter.db keeps times to the millisecond.</summary>
        public ManualTime Time { get; } = new(ManualTime.WholeMillisecondNow());

        public DeviceRegistry Registry => _registries[^1];

        public static async Task<Rig> OpenAsync(LeaseReader? leaseReader = null)
        {
            ConfigFolder folder = new();
            Rig rig = new(folder, new LogManager(false, folder.Path), leaseReader);
            try
            {
                await rig.ReopenAsync();
            }
            catch
            {
                await rig.DisposeAsync();
                throw;
            }

            return rig;
        }

        /// <summary>Opens porter.db and the registry again from what the last one saved, as a restart does.</summary>
        public async Task<DeviceRegistry> ReopenAsync()
        {
            if (_registries.Count > 0)
                await Registry.DisposeAsync();

            _data?.Dispose();
            _data = await DataStore.OpenAsync(Folder.Path, TestContext.Current.CancellationToken);
            DeviceRegistry registry = await DeviceRegistry.OpenAsync(
                _data.Porter,
                Log,
                Arp,
                _leaseReader ?? (() => [.. Leases]),
                ResolveAsync,
                Time,
                CancellationToken.None
            );

            _registries.Add(registry);
            return registry;
        }

        public Task PollAsync() => Registry.PollAsync(TestContext.Current.CancellationToken);

        public string IdOf(string mac) =>
            Registry.List(DateTime.MinValue).Single(d => d.Mac?.ToString() == mac).Id;

        public IEnumerable<string> AddressesOf(string mac) =>
            Registry.Get(IdOf(mac))?.Addresses.Select(static a => a.ToString()) ?? [];

        public DeviceLease Lease(
            string scope,
            string address,
            string mac,
            string? hostName,
            bool reserved,
            int hoursLeft
        ) =>
            new(
                scope,
                IPAddress.Parse(address),
                VendorTableTests.Mac(mac),
                hostName,
                reserved,
                Time.UtcNow,
                Time.UtcNow.AddHours(hoursLeft)
            );

        public async ValueTask DisposeAsync()
        {
            if (_registries.Count > 0)
                await Registry.DisposeAsync();

            _data?.Dispose();
            await Log.DisposeAsync();
            Folder.Dispose();
        }

        private Task<string?> ResolveAsync(IPAddress address, CancellationToken cancellationToken)
        {
            Lookups.Add(address);
            if (FailLookups)
                throw new TimeoutException("no answer");

            return Task.FromResult(Ptr.TryGetValue(address, out string? name) ? name : null);
        }
    }
}
