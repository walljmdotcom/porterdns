using System.IO;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using DnsServerCore.Dhcp;
using DnsServerCore.Dns;
using DnsServerCore.Dns.Zones;
using DnsServerCore.Tests.Fixtures;
using Xunit;

namespace DnsServerCore.Tests.Config;

public sealed class ZoneAndScopeConfigCompatibilityTests
{
    public static TheoryData<string, AuthZoneType> Zones => new()
    {
        { "fixture.test", AuthZoneType.Primary },
        { "signed.fixture.test", AuthZoneType.Primary },
        { "50.168.192.in-addr.arpa", AuthZoneType.Primary },
        { "forward.fixture.test", AuthZoneType.Forwarder },
        { "secondary.fixture.test", AuthZoneType.Secondary },
        { "stub.fixture.test", AuthZoneType.Stub },
    };

    /// <summary>
    /// A zone's records are held per name in a dictionary keyed by record type, and the order they
    /// are written in depends on the order they were added, so the file is compared in any order.
    /// </summary>
    [Theory]
    [MemberData(nameof(Zones))]
    public async Task ZoneFile_SavesTheSameRecordsItLoaded(string zoneName, AuthZoneType type)
    {
        using ConfigFolder folder = new();
        string zonesFolder = folder.PathOf("zones");
        Directory.CreateDirectory(zonesFolder);
        File.Copy(Fixture.PathOf("zones/" + zoneName + ".zone"), Path.Combine(zonesFolder, zoneName + ".zone"));

        await using LogManager log = new(false, folder.Path);
        await using DnsServer server = ServerConfigCompatibilityTests.NewServer(folder, log);
        server.AuthZoneManager.LoadAllZoneFiles();

        AuthZoneInfo? zone = server.AuthZoneManager.GetAuthZoneInfo(zoneName);
        Assert.NotNull(zone);
        Assert.Equal(type, zone.Type);

        using MemoryStream saved = new();
        server.AuthZoneManager.WriteZoneTo(zoneName, saved);
        ByteAssert.SameBytesInAnyOrder(Fixture.Bytes("zones/" + zoneName + ".zone"), saved.ToArray());
    }

    [Fact]
    public async Task DhcpScope_LoadsAndSavesTheBytesItLoaded()
    {
        using ConfigFolder folder = new();
        await using LogManager log = new(false, folder.Path);
        using DhcpServer dhcpServer = new(folder.PathOf("scopes"), log);

        using Scope scope = LoadScope(log, dhcpServer);
        using MemoryStream saved = new();
        scope.WriteTo(saved);

        Assert.Equal(Fixture.Bytes("scopes/Fixture.scope"), saved.ToArray());

        Assert.Equal("Fixture", scope.Name);
        Assert.Equal(IPAddress.Parse("192.168.50.100"), scope.StartingAddress);
        Assert.Equal(IPAddress.Parse("192.168.50.199"), scope.EndingAddress);
        Assert.Equal(12, scope.LeaseTimeHours);
        Assert.Equal(30, scope.LeaseTimeMinutes);
        Assert.Equal(["fixture.test", "home"], scope.DomainSearchList);
        Lease reserved = Assert.Single(scope.ReservedLeases);
        Assert.Equal(IPAddress.Parse("192.168.50.150"), reserved.Address);
        Assert.Equal("printer", reserved.HostName);
        Assert.True(scope.BlockLocallyAdministeredMacAddresses);
    }

    private static Scope LoadScope(LogManager log, DhcpServer dhcpServer)
    {
        using FileStream fixture = Fixture.Open("scopes/Fixture.scope");
        return new Scope(fixture, log, dhcpServer);
    }
}
