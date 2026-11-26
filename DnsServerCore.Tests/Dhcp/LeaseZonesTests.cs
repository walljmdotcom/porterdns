using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using DnsServerCore.Dhcp;
using DnsServerCore.Dns;
using DnsServerCore.Dns.ZoneManagers;
using DnsServerCore.Dns.Zones;
using DnsServerCore.Tests.Config;
using TechnitiumLibrary.Net;
using TechnitiumLibrary.Net.Dns.ResourceRecords;
using Xunit;

namespace DnsServerCore.Tests.Dhcp;

/// <summary>
/// Where a scope's lease records go: the answer for a range names every zone the answer for one of its addresses
/// names, and the DHCP server writes where the answer for an address says. Zones are given as "primary:name" or
/// "copy:name", a copy being a secondary zone, which takes no changes. Port 1 refuses at once, so a copy's refresh
/// fails without waiting.
/// </summary>
public sealed class LeaseZonesTests
{
    private const string Domain = "dhcp.test";

    public static TheoryData<string[], string, string, string, string[]> Ranges => new()
    {
        { [], "192.168.1.10", "192.168.1.40", "255.255.255.0", ["1.168.192.in-addr.arpa make"] },
        {
            ["primary:1.168.192.in-addr.arpa"], "192.168.1.10", "192.168.1.40", "255.255.255.0",
            ["1.168.192.in-addr.arpa"]
        },
        { ["copy:1.168.192.in-addr.arpa"], "192.168.1.10", "192.168.1.40", "255.255.255.0", [] },
        {
            ["copy:168.192.in-addr.arpa"], "192.168.1.10", "192.168.1.40", "255.255.255.0",
            ["1.168.192.in-addr.arpa make"]
        },
        {
            ["primary:20.1.168.192.in-addr.arpa"], "192.168.1.10", "192.168.1.40", "255.255.255.0",
            ["1.168.192.in-addr.arpa make", "20.1.168.192.in-addr.arpa"]
        },
        {
            ["copy:20.1.168.192.in-addr.arpa"], "192.168.1.10", "192.168.1.40", "255.255.255.0",
            ["1.168.192.in-addr.arpa make"]
        },
        {
            ["primary:3.168.192.in-addr.arpa"], "192.168.0.1", "192.168.3.254", "255.255.252.0",
            [
                "0.168.192.in-addr.arpa make", "1.168.192.in-addr.arpa make", "2.168.192.in-addr.arpa make",
                "3.168.192.in-addr.arpa",
            ]
        },
        {
            ["primary:1.168.192.in-addr.arpa"], "192.168.1.129", "192.168.1.254", "255.255.255.128",
            ["1.168.192.in-addr.arpa"]
        },
        {
            [], "192.168.1.5", "192.168.1.6", "255.255.255.252",
            ["5.1.168.192.in-addr.arpa make", "6.1.168.192.in-addr.arpa make"]
        },
        {
            ["primary:1.0.10.in-addr.arpa"], "10.0.0.1", "10.0.3.254", "255.255.0.0",
            ["0.10.in-addr.arpa make", "1.0.10.in-addr.arpa"]
        },
    };

    public static TheoryData<string[], string, string?> Forwards => new()
    {
        { [], Domain, Domain + " make" },
        { ["primary:" + Domain], Domain, Domain },
        { ["copy:" + Domain], Domain, null },
        { ["primary:test"], Domain, "test" },
        { ["copy:test"], Domain, Domain + " make" },
    };

    [Theory]
    [MemberData(nameof(Ranges))]
    public async Task ARange_NamesEveryZoneItsAddressesWouldUse(
        string[] layout,
        string first,
        string last,
        string mask,
        string[] expected
    )
    {
        using ConfigFolder folder = new();
        await using LogManager log = new(false, folder.Path);
        await using DnsServer server = ServerConfigCompatibilityTests.NewServer(folder, log);
        AuthZoneManager zones = server.AuthZoneManager;
        await MakeAsync(zones, layout);
        IPAddress subnetMask = IPAddress.Parse(mask);

        List<LeaseZone> range =
            LeaseZones.ReverseForRange(zones, IPAddress.Parse(first), IPAddress.Parse(last), subnetMask);

        Assert.Equal(expected, range.Select(Text));

        HashSet<LeaseZone> perAddress = [];
        for (uint n = IPAddress.Parse(first).ConvertIpToNumber(); n <= IPAddress.Parse(last).ConvertIpToNumber(); n++)
        {
            if (LeaseZones.Reverse(zones, IPAddressExtensions.ConvertNumberToIp(n), subnetMask) is LeaseZone zone)
                perAddress.Add(zone);
        }

        Assert.Subset(range.ToHashSet(), perAddress);
    }

    [Theory]
    [MemberData(nameof(Forwards))]
    public async Task AScopeDomain_GoesToTheZoneThatTakesItsRecords(string[] layout, string domain, string? expected)
    {
        using ConfigFolder folder = new();
        await using LogManager log = new(false, folder.Path);
        await using DnsServer server = ServerConfigCompatibilityTests.NewServer(folder, log);
        await MakeAsync(server.AuthZoneManager, layout);

        LeaseZone? zone = LeaseZones.Forward(server.AuthZoneManager, domain);

        Assert.Equal(expected, zone is LeaseZone planned ? Text(planned) : null);
    }

    /// <summary>
    /// A lease's PTR record lands in the zone the answer for its address named before the lease, which the server
    /// makes when the answer says to, and nowhere when the answer is a refusal.
    /// </summary>
    [Theory]
    [InlineData("")]
    [InlineData("primary:0.192.in-addr.arpa")]
    [InlineData("primary:10.2.0.192.in-addr.arpa")]
    [InlineData("copy:2.0.192.in-addr.arpa")]
    public async Task TheServer_WritesWhereTheAnswerForTheAddressSays(string layout)
    {
        await using DhcpHarness harness = await DhcpHarness.CreateAsync();
        AuthZoneManager zones = harness.Dns.AuthZoneManager;
        await MakeAsync(zones, layout.Length == 0 ? [] : [layout]);
        IPAddress address = IPAddress.Parse("192.0.2.10");
        LeaseZone? planned = LeaseZones.Reverse(zones, address, DhcpHarness.SubnetMask);

        Scope scope = await harness.NewScopeAsync("192.0.2.10", "192.0.2.20");
        scope.DomainName = Domain;
        Assert.Equal(address, await harness.LeaseAsync(ScopeTests.ClientA, "laptop"));

        string ptrName = ReversePtr.NameOf(address);
        List<string> holding = [.. zones.GetAllZones()
            .Where(zone => (zone.Type == AuthZoneType.Primary)
                && (ptrName.Equals(zone.Name, StringComparison.OrdinalIgnoreCase)
                    || ptrName.EndsWith("." + zone.Name, StringComparison.OrdinalIgnoreCase)))
            .Where(zone => zones.GetRecords(zone.Name, ptrName, DnsResourceRecordType.PTR).Count > 0)
            .Select(static zone => zone.Name)];

        if (planned is LeaseZone zone)
            Assert.Equal([zone.Name], holding);
        else
            Assert.Empty(holding);
    }

    private static async Task MakeAsync(AuthZoneManager zones, string[] layout)
    {
        foreach (string spec in layout)
        {
            string name = spec[(spec.IndexOf(':', StringComparison.Ordinal) + 1)..];
            AuthZoneInfo? made = spec.StartsWith("primary:", StringComparison.Ordinal)
                ? zones.CreatePrimaryZone(name, false)
                : await zones.CreateSecondaryZoneAsync(name, "127.0.0.1:1", ignoreSoaFailure: true);

            Assert.NotNull(made);
        }
    }

    private static string Text(LeaseZone zone) => zone.Name + (zone.MustMake ? " make" : "");
}
