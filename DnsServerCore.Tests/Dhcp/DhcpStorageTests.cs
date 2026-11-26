using System;
using System.Collections.Generic;
using System.Net;
using System.Threading.Tasks;
using DnsServerCore.Dhcp;
using DnsServerCore.Dhcp.Options;
using DnsServerCore.Tests.Auth;
using Xunit;

namespace DnsServerCore.Tests.Dhcp;

/// <summary>
/// A scope change the server is asked to save is in porter.db when the call returns, lease changes are there once the
/// server stops, and a restart reads every scope back as it was.
/// </summary>
public sealed class DhcpStorageTests
{
    private const string ClientA = "00-11-22-33-44-01";
    private const string ClientB = "00-11-22-33-44-02";
    private const string Printer = "00-11-22-33-44-09";

    /// <summary>
    /// A scope with every option set, a lease, a reservation, and a declined address, then renamed. Each saved change
    /// is checked in porter.db right after its call, and after a restart the scope describes the same.
    /// </summary>
    [Fact]
    public async Task EveryChange_IsInPorterDb_AndSurvivesARestart()
    {
        using ConfigFolder folder = new();
        await using LogManager log = new(false, folder.Path);
        FakeDhcpNetwork network = new();
        network.SetInterfaces(FakeDhcpNetwork.Static(DhcpHarness.ServerAddress, DhcpHarness.InterfaceIndex));

        List<string> before;
        using (DhcpServer first = ScopeStore.NewServer(folder, log, network))
        {
            await ScopeStore.OpenAsync(first, folder.Path);
            await first.DeleteScopeAsync("Default");

            Scope scope = await DhcpHarness.AddScopeAsync(first, () => EveryOption(log, first));
            Assert.True(scope.Enabled, "The scope didn't turn on.");
            Assert.Equal(["Lan"], await ScopeStore.NamesAsync(folder.Path));
            Assert.Equal(1L, await CountAsync(folder, "dhcp_scope_exclusions"));
            Assert.Equal(7L, await CountAsync(folder, "dhcp_scope_addresses"));

            IPAddress first10 = IPAddress.Parse("192.0.2.10");
            Assert.Equal(first10, await DhcpHarness.LeaseAsync(first, ClientA, "laptop"));
            Assert.Null(await DhcpHarness.ExchangeAsync(first, DhcpHarness.Decline(ClientA, first10)));
            Assert.Equal(IPAddress.Parse("192.0.2.11"), await DhcpHarness.LeaseAsync(first, ClientB, "phone"));

            Lease reservation = new(
                LeaseType.Reserved,
                "printer",
                DhcpMessageHardwareAddressType.Ethernet,
                Printer,
                IPAddress.Parse("192.0.2.40"),
                "by the door"
            );
            Assert.True(scope.TryReserve(reservation));

            // Set after the leases: an offer resolves these names through a DNS server, and this server has none.
            scope.NtpServerDomainNames = ["time.example.test"];
            await first.SaveScopeAsync("Lan");

            Assert.Equal(1L, await CountAsync(folder, "dhcp_leases WHERE reservation = 1"));
            Assert.Equal(1L, await CountAsync(folder, "dhcp_leases WHERE reservation = 0"));
            Assert.Equal(1L, await CountAsync(folder, "dhcp_declined_addresses"));

            await first.RenameScopeAsync("Lan", "Home");
            Assert.Equal(["Home"], await ScopeStore.NamesAsync(folder.Path));

            before = ScopeStore.Describe(scope);
            await first.StopAsync();
        }

        using DhcpServer second = ScopeStore.NewServer(folder, log, network);
        await ScopeStore.OpenAsync(second, folder.Path);

        Scope loaded = Assert.Single(second.Scopes.Values);
        Assert.Equal(before, ScopeStore.Describe(loaded));
        Assert.Single(loaded.DeclinedAddresses);

        await second.StopAsync();
    }

    /// <summary>A lease handed out between saves is written when the server stops.</summary>
    [Fact]
    public async Task ALeaseNoCallSaved_IsWrittenAtStop()
    {
        using ConfigFolder folder = new();
        await using LogManager log = new(false, folder.Path);
        FakeDhcpNetwork network = new();
        network.SetInterfaces(FakeDhcpNetwork.Static(DhcpHarness.ServerAddress, DhcpHarness.InterfaceIndex));

        using (DhcpServer first = ScopeStore.NewServer(folder, log, network))
        {
            await ScopeStore.OpenAsync(first, folder.Path);
            await DhcpHarness.AddScopeAsync(first, () => NewScope(log, first));

            Assert.NotNull(await DhcpHarness.LeaseAsync(first, ClientA));
            Assert.Equal(0L, await CountAsync(folder, "dhcp_leases"));

            await first.StopAsync();
        }

        Assert.Equal(1L, await CountAsync(folder, "dhcp_leases"));
    }

    /// <summary>A scope turned off is off after a restart, and one deleted is gone.</summary>
    [Fact]
    public async Task TurningOffAndDeleting_AreSavedWhenTheyReturn()
    {
        using ConfigFolder folder = new();
        await using LogManager log = new(false, folder.Path);
        FakeDhcpNetwork network = new();
        network.SetInterfaces(FakeDhcpNetwork.Static(DhcpHarness.ServerAddress, DhcpHarness.InterfaceIndex));

        using DhcpServer server = ScopeStore.NewServer(folder, log, network);
        await ScopeStore.OpenAsync(server, folder.Path);
        await DhcpHarness.AddScopeAsync(server, () => NewScope(log, server));
        Assert.Equal(1L, await EnabledAsync(folder, "Lan"));

        Assert.True(await server.DisableScopeAsync("Lan", throwException: true));
        Assert.Equal(0L, await EnabledAsync(folder, "Lan"));

        Assert.True(await server.EnableScopeAsync("Lan", throwException: true));
        Assert.Equal(1L, await EnabledAsync(folder, "Lan"));

        await server.DeleteScopeAsync("Lan");
        Assert.DoesNotContain("Lan", await ScopeStore.NamesAsync(folder.Path));

        await server.StopAsync();
    }

    private static Scope NewScope(LogManager log, DhcpServer server) =>
        new(
            "Lan",
            true,
            IPAddress.Parse("192.0.2.10"),
            IPAddress.Parse("192.0.2.50"),
            DhcpHarness.SubnetMask,
            log,
            server
        );

    /// <summary>A scope with every setting and option away from its default, except NTP servers given by name.</summary>
    private static Scope EveryOption(LogManager log, DhcpServer server)
    {
        Scope scope = NewScope(log, server);

        scope.LeaseTimeDays = 2;
        scope.LeaseTimeHours = 3;
        scope.LeaseTimeMinutes = 4;
        scope.OfferDelayTime = 5;
        scope.PingCheckEnabled = false;
        scope.PingCheckTimeout = 250;
        scope.PingCheckRetries = 1;
        scope.DomainName = "lan.test";
        scope.DomainSearchList = ["lan.test", "example.test"];
        scope.DnsUpdates = false;
        scope.DnsOverwriteForDynamicLease = true;
        scope.DnsTtl = 120;
        scope.ServerAddress = IPAddress.Parse("192.0.2.2");
        scope.ServerHostName = "boot";
        scope.BootFileName = "pxe.bin";
        scope.RouterAddress = IPAddress.Parse("192.0.2.1");
        scope.DnsServers = [IPAddress.Parse("192.0.2.53"), IPAddress.Parse("192.0.2.54")];
        scope.WinsServers = [IPAddress.Parse("192.0.2.60")];
        scope.NtpServers = [IPAddress.Parse("192.0.2.61")];
        scope.StaticRoutes =
        [
            new ClasslessStaticRouteOption.Route(
                IPAddress.Parse("198.51.100.0"),
                IPAddress.Parse("255.255.255.0"),
                IPAddress.Parse("192.0.2.1")
            ),
        ];
        byte[] vendorA = [1, 2, 3];
        byte[] anyVendor = [4];
        scope.VendorInfo = new Dictionary<string, VendorSpecificInformationOption>
        {
            ["vendor-a"] = new VendorSpecificInformationOption(vendorA),
            [""] = new VendorSpecificInformationOption(anyVendor),
        };
        scope.CAPWAPAcIpAddresses = [IPAddress.Parse("192.0.2.62"), IPAddress.Parse("192.0.2.63")];
        scope.TftpServerAddresses = [IPAddress.Parse("192.0.2.64")];
        byte[] siteOption = [9, 8, 7];
        scope.GenericOptions = [new DhcpOption((DhcpOptionCode)224, siteOption)];
        scope.Exclusions = [new Exclusion(IPAddress.Parse("192.0.2.45"), IPAddress.Parse("192.0.2.50"))];
        scope.AllowOnlyReservedLeases = false;
        scope.BlockLocallyAdministeredMacAddresses = true;
        scope.IgnoreClientIdentifierOption = true;

        return scope;
    }

    private static async Task<long> CountAsync(ConfigFolder folder, string from) =>
        (long)((await AuthStore.RowsAsync(folder.Path, "SELECT count(*) FROM " + from))[0][0] ?? 0L);

    private static async Task<long> EnabledAsync(ConfigFolder folder, string scopeName) =>
        (long)((await AuthStore.RowsAsync(
            folder.Path,
            "SELECT enabled FROM dhcp_scopes WHERE name = '" + scopeName + "'"
        ))[0][0] ?? -1L);
}
