using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using DnsServerCore.Dhcp;
using DnsServerCore.Dns.ResourceRecords;
using DnsServerCore.Dns.Zones;
using DnsServerCore.Tests.Blocking;
using TechnitiumLibrary.Net.Dns;
using TechnitiumLibrary.Net.Dns.ResourceRecords;
using Xunit;

namespace DnsServerCore.Tests.Dhcp;

/// <summary>
/// The A and PTR records a lease puts in the DNS server's zones when the scope has a domain name
/// and DNS updates on, and their removal when the lease ends.
/// </summary>
public sealed class LeaseDnsRecordTests
{
    private const string Domain = "dhcp.test";
    private const string ReverseZone = "2.0.192.in-addr.arpa";

    [Fact]
    public async Task Lease_CreatesTheZonesAndAnARecordAndPtrForItsHostName()
    {
        await using DhcpHarness harness = await DhcpHarness.CreateAsync();
        Scope scope = await NewScopeAsync(harness);

        IPAddress? address = await harness.LeaseAsync(ScopeTests.ClientA, "Laptop One");

        Assert.Equal(IPAddress.Parse("192.0.2.10"), address);
        Assert.Equal(AuthZoneType.Primary, harness.Dns.AuthZoneManager.GetAuthZoneInfo(Domain)?.Type);
        Assert.Equal(AuthZoneType.Primary, harness.Dns.AuthZoneManager.GetAuthZoneInfo(ReverseZone)?.Type);

        // The host name keeps its case, and a space becomes a hyphen.
        DnsResourceRecord a = Assert.Single(AddressRecords(harness, "laptop-one." + Domain));
        Assert.Equal("Laptop-One." + Domain, a.Name);
        Assert.Equal(IPAddress.Parse("192.0.2.10"), ((DnsARecordData)a.RDATA).Address);
        Assert.Equal(600u, a.TTL);
        Assert.Equal("Via 'Test' DHCP scope", a.GetAuthGenericRecordInfo().Comments);
        Assert.Equal(["Laptop-One." + Domain], PtrTargets(harness, "10." + ReverseZone));
    }

    [Fact]
    public async Task ReleasedLease_RemovesItsRecords()
    {
        await using DhcpHarness harness = await DhcpHarness.CreateAsync();
        Scope scope = await NewScopeAsync(harness);
        await harness.LeaseAsync(ScopeTests.ClientA, "laptop");

        scope.ReleaseLease(scope.Leases.Single().Value);

        Assert.Empty(AddressRecords(harness, "laptop." + Domain));
        Assert.Empty(PtrTargets(harness, "10." + ReverseZone));
    }

    [Fact]
    public async Task ExpiredLease_RemovesItsRecordsWhenRemoved()
    {
        await using DhcpHarness harness = await DhcpHarness.CreateAsync();
        Scope scope = await NewScopeAsync(harness);
        scope.LeaseTimeDays = 0;
        scope.LeaseTimeHours = 0;
        scope.LeaseTimeMinutes = 0;
        await harness.LeaseAsync(ScopeTests.ClientA, "laptop");
        Assert.Single(AddressRecords(harness, "laptop." + Domain));

        await DnsRequest.WaitUntilAsync(() => scope.RemoveExpiredLeases() > 0, "the lease to expire");

        Assert.Empty(AddressRecords(harness, "laptop." + Domain));
        Assert.Empty(PtrTargets(harness, "10." + ReverseZone));
    }

    [Fact]
    public async Task DnsUpdatesOff_AddsNoRecordsOrZones()
    {
        await using DhcpHarness harness = await DhcpHarness.CreateAsync();
        Scope scope = await NewScopeAsync(harness);
        scope.DnsUpdates = false;

        await harness.LeaseAsync(ScopeTests.ClientA, "laptop");

        Assert.Null(harness.Dns.AuthZoneManager.GetAuthZoneInfo(Domain));
        Assert.Null(harness.Dns.AuthZoneManager.GetAuthZoneInfo(ReverseZone));
    }

    [Fact]
    public async Task ClientWithoutAHostName_GetsALeaseButNoRecords()
    {
        await using DhcpHarness harness = await DhcpHarness.CreateAsync();
        Scope scope = await NewScopeAsync(harness);

        Assert.NotNull(await harness.LeaseAsync(ScopeTests.ClientA));

        Assert.Null(harness.Dns.AuthZoneManager.GetAuthZoneInfo(Domain));
    }

    [Fact]
    public async Task ReservedLeaseWithAHostName_GetsRecordsWhenReserved_AndKeepsThemAfterRelease()
    {
        await using DhcpHarness harness = await DhcpHarness.CreateAsync();
        Scope scope = await NewScopeAsync(harness);

        scope.TryAddReservedLease(ScopeTests.Reserved(ScopeTests.ClientB, "192.0.2.15", "printer"));
        Assert.Single(AddressRecords(harness, "printer." + Domain));

        Assert.Equal(IPAddress.Parse("192.0.2.15"), await harness.LeaseAsync(ScopeTests.ClientB, "client-chosen"));
        Assert.Empty(AddressRecords(harness, "client-chosen." + Domain));
        Assert.Equal(["printer." + Domain], PtrTargets(harness, "15." + ReverseZone));

        scope.ReleaseLease(scope.Leases.Single().Value);
        Assert.Single(AddressRecords(harness, "printer." + Domain));

        Assert.True(scope.TryRemoveReservedLease(ScopeTests.ClientB));
        Assert.Empty(AddressRecords(harness, "printer." + Domain));
    }

    [Fact]
    public async Task DynamicLease_DoesNotOverwriteAnARecordWithAnotherAddress()
    {
        await using DhcpHarness harness = await DhcpHarness.CreateAsync();
        Scope scope = await NewScopeAsync(harness);
        harness.Dns.AuthZoneManager.CreatePrimaryZone(Domain);
        harness.Dns.AuthZoneManager.SetRecord(
            Domain,
            new DnsResourceRecord("nas." + Domain, DnsResourceRecordType.A, DnsClass.IN, 300, new DnsARecordData(IPAddress.Parse("192.0.2.200")))
        );

        await harness.LeaseAsync(ScopeTests.ClientA, "nas");

        DnsResourceRecord a = Assert.Single(AddressRecords(harness, "nas." + Domain));
        Assert.Equal(IPAddress.Parse("192.0.2.200"), ((DnsARecordData)a.RDATA).Address);
    }

    private static async Task<Scope> NewScopeAsync(DhcpHarness harness)
    {
        Scope scope = await harness.NewScopeAsync("192.0.2.10", "192.0.2.20");
        scope.DomainName = Domain;
        scope.DnsTtl = 600;
        return scope;
    }

    private static IReadOnlyList<DnsResourceRecord> AddressRecords(DhcpHarness harness, string name) =>
        harness.Dns.AuthZoneManager.GetRecords(Domain, name, DnsResourceRecordType.A);

    private static List<string> PtrTargets(DhcpHarness harness, string name) =>
        harness.Dns.AuthZoneManager.GetRecords(ReverseZone, name, DnsResourceRecordType.PTR)
            .Select(static record => ((DnsPTRRecordData)record.RDATA).Domain)
            .ToList();
}
