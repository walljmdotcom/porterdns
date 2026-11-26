using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Threading.Tasks;
using DnsServerCore.Dhcp;
using Xunit;

namespace DnsServerCore.Tests.Dhcp;

/// <summary>
/// How turning a scope on picks its interface, the step the server runs between reading the host's interfaces and
/// binding port 67, and the bind and release themselves through a network that needs no socket.
/// </summary>
public sealed class ScopeInterfaceTests
{
    private const string Other = "198.51.100.1";
    private const string InNetwork = "192.0.2.1";

    public static TheoryData<string, string[], string?, int> Picks =>
        new()
        {
            // name, interfaces as address/index/assignment, expected address (null for none), expected index
            { "the address in the scope's network", [Other + "/3/static", InNetwork + "/7/static"], InNetwork, 7 },
            { "the first of two in the network", [InNetwork + "/7/static", "192.0.2.2/8/static"], InNetwork, 7 },
            { "one whose assignment the platform can't tell", [InNetwork + "/7/unknown"], InNetwork, 7 },
            { "every address for relays when none is in the network", [Other + "/3/static"], "0.0.0.0", -1 },
            { "a match over the relay fallback", [Other + "/3/static", InNetwork + "/9/unknown"], InNetwork, 9 },
            { "nothing when no address is static", [Other + "/3/unknown", "203.0.113.5/4/dhcp"], null, 0 },
            { "nothing when the host has no IPv4 address", [], null, 0 },
        };

    [Theory]
    [MemberData(nameof(Picks))]
    public void FindInterface_Picks(string name, string[] interfaces, string? address, int index)
    {
        using Scope scope = NewScope();

        bool found = scope.FindInterface(Parse(interfaces));

        Assert.True(found == (address is not null), name);
        if (address is not null)
        {
            Assert.Equal(IPAddress.Parse(address), scope.InterfaceAddress);
            Assert.Equal(index, scope.InterfaceIndex);
        }
    }

    [Fact]
    public void FindInterface_RefusesAnAddressInTheNetworkThatAnotherDhcpServerGaveOut()
    {
        using Scope scope = NewScope();
        InterfaceAddress dynamic = new(
            IPAddress.Parse(InNetwork),
            7,
            AddressAssignment.Dhcp,
            IPAddress.Parse("192.0.2.254")
        );

        Assert.Throws<DhcpServerException>(() =>
            scope.FindInterface([FakeDhcpNetwork.Static(Other, 3), dynamic]));
    }

    /// <summary>The host's own interfaces are read without a socket; only IPv4 addresses come back.</summary>
    [Fact]
    public void SystemInterfaces_ListsOnlyIPv4()
    {
        Assert.All(
            SystemInterfaces.Read(),
            static address => Assert.Equal(AddressFamily.InterNetwork, address.Address.AddressFamily)
        );
    }

    [Fact]
    public async Task TurningAScopeOnAndOff_BindsAndReleasesThePortOnItsInterface()
    {
        await using DhcpHarness harness = await DhcpHarness.CreateAsync();
        Scope scope = await harness.NewScopeAsync("192.0.2.10", "192.0.2.20");

        Assert.Equal(DhcpHarness.ServerAddress, scope.InterfaceAddress);
        Assert.Equal(["0.0.0.0:67", "192.0.2.1:67"], harness.Network.Bound);

        Assert.True(await harness.Server.DisableScopeAsync("Test", throwException: true));
        Assert.False(scope.Enabled);
        Assert.Empty(harness.Network.Bound);

        Assert.True(await harness.Server.EnableScopeAsync("Test", throwException: true));
        Assert.Equal(2, harness.Network.Bound.Count);
    }

    [Fact]
    public async Task APortThatWontBind_LeavesTheScopeOff_AndNothingBound()
    {
        await using DhcpHarness harness = await DhcpHarness.CreateAsync();
        await harness.NewScopeAsync("192.0.2.10", "192.0.2.20");
        await harness.Server.DisableScopeAsync("Test", throwException: true);
        harness.Network.RefuseBinds = true;

        await Assert.ThrowsAsync<SocketException>(() => harness.Server.EnableScopeAsync("Test", throwException: true));

        Assert.False(harness.Server.Scopes["Test"].Enabled);
        Assert.Empty(harness.Network.Bound);
    }

    private static Scope NewScope() =>
        new(
            "Interfaces",
            false,
            IPAddress.Parse("192.0.2.10"),
            IPAddress.Parse("192.0.2.20"),
            IPAddress.Parse("255.255.255.0"),
            null,
            null
        );

    private static List<InterfaceAddress> Parse(string[] interfaces)
    {
        List<InterfaceAddress> parsed = [];
        foreach (string entry in interfaces)
        {
            string[] parts = entry.Split('/');
            AddressAssignment assignment = parts[2] switch
            {
                "static" => AddressAssignment.Static,
                "dhcp" => AddressAssignment.Dhcp,
                _ => AddressAssignment.Unknown,
            };
            parsed.Add(
                new InterfaceAddress(
                    IPAddress.Parse(parts[0]),
                    int.Parse(parts[1], System.Globalization.CultureInfo.InvariantCulture),
                    assignment,
                    assignment == AddressAssignment.Dhcp ? IPAddress.Parse("203.0.113.1") : null
                )
            );
        }

        return parsed;
    }
}
