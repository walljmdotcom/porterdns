using System;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using DnsServerCore.Dhcp;
using DnsServerCore.Dhcp.Options;
using DnsServerCore.Tests.Blocking;
using Xunit;

namespace DnsServerCore.Tests.Dhcp;

/// <summary>
/// Offers, reservations, and lease expiry in one scope, driven through <see cref="DhcpHarness"/>
/// rather than a socket on port 67.
/// </summary>
public sealed class ScopeTests
{
    internal const string ClientA = "00-11-22-33-44-0A";
    internal const string ClientB = "00-11-22-33-44-0B";
    private const string ClientC = "00-11-22-33-44-0C";

    [Fact]
    public async Task Offer_CarriesTheAddressAndTheScopeOptions()
    {
        await using DhcpHarness harness = new();
        Scope scope = harness.NewScope("192.0.2.10", "192.0.2.20");
        scope.LeaseTimeDays = 0;
        scope.LeaseTimeHours = 2;
        scope.RouterAddress = IPAddress.Parse("192.0.2.1");
        scope.DomainName = "dhcp.test";

        DhcpMessage? offer = await harness.OfferAsync(scope, DhcpHarness.Discover(ClientA));

        Assert.NotNull(offer);
        Assert.Equal(DhcpMessageOpCode.BootReply, offer.OpCode);
        Assert.Equal(IPAddress.Parse("192.0.2.10"), offer.YourClientIpAddress);
        Assert.Equal(DhcpMessageType.Offer, offer.DhcpMessageType.Type);
        Assert.Equal(DhcpHarness.ServerAddress, offer.ServerIdentifier.Address);
        Assert.Equal(7200u, DhcpHarness.OptionOf<IpAddressLeaseTimeOption>(offer).LeaseTime);
        Assert.Equal(DhcpHarness.SubnetMask, DhcpHarness.OptionOf<SubnetMaskOption>(offer).SubnetMask);
        Assert.Equal([IPAddress.Parse("192.0.2.1")], DhcpHarness.OptionOf<RouterOption>(offer).Addresses);
        Assert.Equal("dhcp.test", DhcpHarness.OptionOf<DomainNameOption>(offer).DomainName);
    }

    [Fact]
    public async Task Ack_CommitsTheOfferedAddressAsALease()
    {
        await using DhcpHarness harness = new();
        Scope scope = harness.NewScope("192.0.2.10", "192.0.2.20");

        DhcpMessage? offer = await harness.OfferAsync(scope, DhcpHarness.Discover(ClientA));
        Assert.NotNull(offer);
        DhcpMessage? ack = await harness.AckAsync(scope, DhcpHarness.Request(ClientA, offer.YourClientIpAddress, "laptop"));

        Assert.NotNull(ack);
        Assert.Equal(DhcpMessageType.Ack, ack.DhcpMessageType.Type);
        Assert.Equal(offer.YourClientIpAddress, ack.YourClientIpAddress);
        Lease lease = Assert.Single(scope.Leases).Value;
        Assert.Equal(LeaseType.Dynamic, lease.Type);
        Assert.Equal(offer.YourClientIpAddress, lease.Address);
        Assert.Equal("laptop", lease.HostName);
    }

    [Fact]
    public async Task ClientThatAlreadyHasALease_IsOfferedTheSameAddressAgain()
    {
        await using DhcpHarness harness = new();
        Scope scope = harness.NewScope("192.0.2.10", "192.0.2.20");

        IPAddress? first = await harness.LeaseAsync(scope, ClientA);
        await harness.LeaseAsync(scope, ClientB);
        DhcpMessage? again = await harness.OfferAsync(scope, DhcpHarness.Discover(ClientA));

        Assert.Equal(IPAddress.Parse("192.0.2.10"), first);
        Assert.Equal(first, again?.YourClientIpAddress);
    }

    [Theory]
    [InlineData("192.0.2.10", "192.0.2.14", new[] { "192.0.2.15", "192.0.2.16" })]
    [InlineData("192.0.2.11", "192.0.2.12", new[] { "192.0.2.10", "192.0.2.13" })]
    [InlineData("192.0.2.18", "192.0.2.20", new[] { "192.0.2.10", "192.0.2.11" })]
    public async Task Offers_SkipExcludedAddresses(string excludedFrom, string excludedTo, string[] expected)
    {
        await using DhcpHarness harness = new();
        Scope scope = harness.NewScope("192.0.2.10", "192.0.2.20");
        scope.Exclusions = [new Exclusion(IPAddress.Parse(excludedFrom), IPAddress.Parse(excludedTo))];

        IPAddress? first = await harness.LeaseAsync(scope, ClientA);
        IPAddress? second = await harness.LeaseAsync(scope, ClientB);

        Assert.Equal([IPAddress.Parse(expected[0]), IPAddress.Parse(expected[1])], [first, second]);
    }

    [Theory]
    [InlineData("192.0.2.15", "192.0.2.15")]
    [InlineData("192.0.2.12", "192.0.2.10")]
    [InlineData("198.51.100.5", "192.0.2.10")]
    public async Task RequestedAddressInDiscover_IsOfferedWhenFreeInRangeAndNotExcluded(string requested, string offered)
    {
        await using DhcpHarness harness = new();
        Scope scope = harness.NewScope("192.0.2.10", "192.0.2.20");
        scope.Exclusions = [new Exclusion(IPAddress.Parse("192.0.2.12"), IPAddress.Parse("192.0.2.12"))];

        DhcpMessage? offer = await harness.OfferAsync(scope, DhcpHarness.Discover(ClientA, requested: requested));

        Assert.Equal(IPAddress.Parse(offered), offer?.YourClientIpAddress);
    }

    [Fact]
    public async Task ExhaustedRange_GetsNoOffer()
    {
        await using DhcpHarness harness = new();
        Scope scope = harness.NewScope("192.0.2.10", "192.0.2.11");

        Assert.NotNull(await harness.LeaseAsync(scope, ClientA));
        Assert.NotNull(await harness.LeaseAsync(scope, ClientB));

        Assert.Null(await harness.OfferAsync(scope, DhcpHarness.Discover(ClientC)));
    }

    [Fact]
    public async Task ReservedClient_GetsItsReservedAddress_AndOthersSkipIt()
    {
        await using DhcpHarness harness = new();
        Scope scope = harness.NewScope("192.0.2.10", "192.0.2.20");
        Assert.True(scope.TryAddReservedLease(Reserved(ClientB, "192.0.2.10")));

        IPAddress? dynamicClient = await harness.LeaseAsync(scope, ClientA);
        IPAddress? reservedClient = await harness.LeaseAsync(scope, ClientB);

        Assert.Equal(IPAddress.Parse("192.0.2.11"), dynamicClient);
        Assert.Equal(IPAddress.Parse("192.0.2.10"), reservedClient);
        Assert.Equal(LeaseType.Reserved, scope.GetExistingLeaseOrOffer(DhcpHarness.Discover(ClientB)).Type);
    }

    [Fact]
    public async Task AllowOnlyReservedLeases_OffersNothingToAnUnreservedClient()
    {
        await using DhcpHarness harness = new();
        Scope scope = harness.NewScope("192.0.2.10", "192.0.2.20");
        scope.AllowOnlyReservedLeases = true;
        scope.TryAddReservedLease(Reserved(ClientB, "192.0.2.15"));

        Assert.Null(await harness.OfferAsync(scope, DhcpHarness.Discover(ClientA)));
        Assert.Equal(IPAddress.Parse("192.0.2.15"), await harness.LeaseAsync(scope, ClientB));
    }

    /// <summary>
    /// A zero lease time makes the lease expire as soon as the UTC clock moves on. Expired leases
    /// stay in the scope, still holding their address, until the server's maintenance timer calls
    /// <see cref="Scope.RemoveExpiredLeases"/>, which the test calls instead.
    /// </summary>
    [Fact]
    public async Task ExpiredLease_FreesItsAddressForTheNextClient_OnceRemoved()
    {
        await using DhcpHarness harness = new();
        Scope scope = harness.NewScope("192.0.2.10", "192.0.2.11");
        scope.Exclusions = [new Exclusion(IPAddress.Parse("192.0.2.11"), IPAddress.Parse("192.0.2.11"))];
        scope.LeaseTimeDays = 0;
        scope.LeaseTimeHours = 0;
        scope.LeaseTimeMinutes = 0;

        Assert.Equal(IPAddress.Parse("192.0.2.10"), await harness.LeaseAsync(scope, ClientA));
        Lease lease = scope.Leases.Single().Value;
        await DnsRequest.WaitUntilAsync(() => DateTime.UtcNow > lease.LeaseExpires, "the lease time to pass");
        Assert.Null(await harness.OfferAsync(scope, DhcpHarness.Discover(ClientC)));

        int removed = 0;
        await DnsRequest.WaitUntilAsync(() => (removed += scope.RemoveExpiredLeases()) > 0, "the lease to expire");

        Assert.Equal(1, removed);
        Assert.Empty(scope.Leases);
        DhcpMessage? offer = await harness.OfferAsync(scope, DhcpHarness.Discover(ClientB));
        Assert.Equal(IPAddress.Parse("192.0.2.10"), offer?.YourClientIpAddress);
    }

    /// <summary>
    /// Records current behavior, which looks like a bug. When the pool is full, the scope leaves a
    /// placeholder offer for the client, meant to mark a DISCOVER in progress, and never removes it.
    /// Every DISCOVER from that client then gets nothing until the placeholder ages out of the offer
    /// list, 60 seconds later, even when an address frees up in the meantime. Another client gets
    /// the freed address at once.
    /// </summary>
    [Fact]
    public async Task ClientTurnedAwayFromAFullPool_GetsNoOfferOnceAnAddressFrees_RecordsCurrentBehavior()
    {
        await using DhcpHarness harness = new();
        Scope scope = harness.NewScope("192.0.2.10", "192.0.2.11");
        scope.Exclusions = [new Exclusion(IPAddress.Parse("192.0.2.11"), IPAddress.Parse("192.0.2.11"))];

        await harness.LeaseAsync(scope, ClientA);
        Assert.Null(await harness.OfferAsync(scope, DhcpHarness.Discover(ClientB)));

        scope.ReleaseLease(scope.Leases.Single().Value);

        Assert.Null(await harness.OfferAsync(scope, DhcpHarness.Discover(ClientB)));
        DhcpMessage? offer = await harness.OfferAsync(scope, DhcpHarness.Discover(ClientC));
        Assert.Equal(IPAddress.Parse("192.0.2.10"), offer?.YourClientIpAddress);
    }

    [Fact]
    public async Task LeaseThatHasNotExpired_IsNotRemoved()
    {
        await using DhcpHarness harness = new();
        Scope scope = harness.NewScope("192.0.2.10", "192.0.2.20");
        scope.LeaseTimeHours = 1;

        await harness.LeaseAsync(scope, ClientA);

        Assert.Equal(0, scope.RemoveExpiredLeases());
        Assert.Single(scope.Leases);
    }

    internal static Lease Reserved(string mac, string address, string? hostName = null) =>
        new(LeaseType.Reserved, hostName, DhcpMessageHardwareAddressType.Ethernet, mac, IPAddress.Parse(address), null);
}
