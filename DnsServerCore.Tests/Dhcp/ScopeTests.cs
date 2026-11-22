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
        await using DhcpHarness harness = await DhcpHarness.CreateAsync();
        Scope scope = await harness.NewScopeAsync("192.0.2.10", "192.0.2.20");
        scope.LeaseTimeDays = 0;
        scope.LeaseTimeHours = 2;
        scope.RouterAddress = IPAddress.Parse("192.0.2.1");
        scope.DomainName = "dhcp.test";

        DhcpMessage? offer = await harness.OfferAsync(DhcpHarness.Discover(ClientA));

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
        await using DhcpHarness harness = await DhcpHarness.CreateAsync();
        Scope scope = await harness.NewScopeAsync("192.0.2.10", "192.0.2.20");

        DhcpMessage? offer = await harness.OfferAsync(DhcpHarness.Discover(ClientA));
        Assert.NotNull(offer);
        DhcpMessage? ack = await harness.ExchangeAsync(DhcpHarness.Request(ClientA, offer.YourClientIpAddress, "laptop"));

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
        await using DhcpHarness harness = await DhcpHarness.CreateAsync();
        Scope scope = await harness.NewScopeAsync("192.0.2.10", "192.0.2.20");

        IPAddress? first = await harness.LeaseAsync(ClientA);
        await harness.LeaseAsync(ClientB);
        DhcpMessage? again = await harness.OfferAsync(DhcpHarness.Discover(ClientA));

        Assert.Equal(IPAddress.Parse("192.0.2.10"), first);
        Assert.Equal(first, again?.YourClientIpAddress);
    }

    [Theory]
    [InlineData("192.0.2.10", "192.0.2.14", new[] { "192.0.2.15", "192.0.2.16" })]
    [InlineData("192.0.2.11", "192.0.2.12", new[] { "192.0.2.10", "192.0.2.13" })]
    [InlineData("192.0.2.18", "192.0.2.20", new[] { "192.0.2.10", "192.0.2.11" })]
    public async Task Offers_SkipExcludedAddresses(string excludedFrom, string excludedTo, string[] expected)
    {
        await using DhcpHarness harness = await DhcpHarness.CreateAsync();
        Scope scope = await harness.NewScopeAsync("192.0.2.10", "192.0.2.20");
        scope.Exclusions = [new Exclusion(IPAddress.Parse(excludedFrom), IPAddress.Parse(excludedTo))];

        IPAddress? first = await harness.LeaseAsync(ClientA);
        IPAddress? second = await harness.LeaseAsync(ClientB);

        Assert.Equal([IPAddress.Parse(expected[0]), IPAddress.Parse(expected[1])], [first, second]);
    }

    [Theory]
    [InlineData("192.0.2.15", "192.0.2.15")]
    [InlineData("192.0.2.12", "192.0.2.10")]
    [InlineData("198.51.100.5", "192.0.2.10")]
    public async Task RequestedAddressInDiscover_IsOfferedWhenFreeInRangeAndNotExcluded(string requested, string offered)
    {
        await using DhcpHarness harness = await DhcpHarness.CreateAsync();
        Scope scope = await harness.NewScopeAsync("192.0.2.10", "192.0.2.20");
        scope.Exclusions = [new Exclusion(IPAddress.Parse("192.0.2.12"), IPAddress.Parse("192.0.2.12"))];

        DhcpMessage? offer = await harness.OfferAsync(DhcpHarness.Discover(ClientA, requested: requested));

        Assert.Equal(IPAddress.Parse(offered), offer?.YourClientIpAddress);
    }

    [Fact]
    public async Task ExhaustedRange_GetsNoOffer()
    {
        await using DhcpHarness harness = await DhcpHarness.CreateAsync();
        Scope scope = await harness.NewScopeAsync("192.0.2.10", "192.0.2.11");

        Assert.NotNull(await harness.LeaseAsync(ClientA));
        Assert.NotNull(await harness.LeaseAsync(ClientB));

        Assert.Null(await harness.OfferAsync(DhcpHarness.Discover(ClientC)));
    }

    [Fact]
    public async Task ReservedClient_GetsItsReservedAddress_AndOthersSkipIt()
    {
        await using DhcpHarness harness = await DhcpHarness.CreateAsync();
        Scope scope = await harness.NewScopeAsync("192.0.2.10", "192.0.2.20");
        Assert.True(scope.TryAddReservedLease(Reserved(ClientB, "192.0.2.10")));

        IPAddress? dynamicClient = await harness.LeaseAsync(ClientA);
        IPAddress? reservedClient = await harness.LeaseAsync(ClientB);

        Assert.Equal(IPAddress.Parse("192.0.2.11"), dynamicClient);
        Assert.Equal(IPAddress.Parse("192.0.2.10"), reservedClient);
        Assert.Equal(LeaseType.Reserved, scope.GetExistingLeaseOrOffer(DhcpHarness.Discover(ClientB)).Type);
    }

    [Fact]
    public async Task AllowOnlyReservedLeases_OffersNothingToAnUnreservedClient()
    {
        await using DhcpHarness harness = await DhcpHarness.CreateAsync();
        Scope scope = await harness.NewScopeAsync("192.0.2.10", "192.0.2.20");
        scope.AllowOnlyReservedLeases = true;
        scope.TryAddReservedLease(Reserved(ClientB, "192.0.2.15"));

        Assert.Null(await harness.OfferAsync(DhcpHarness.Discover(ClientA)));
        Assert.Equal(IPAddress.Parse("192.0.2.15"), await harness.LeaseAsync(ClientB));
    }

    /// <summary>
    /// A zero lease time makes the lease expire as soon as the UTC clock moves on. Expired leases
    /// stay in the scope, still holding their address, until the server's maintenance timer calls
    /// <see cref="Scope.RemoveExpiredLeases"/>, which the test calls instead.
    /// </summary>
    [Fact]
    public async Task ExpiredLease_FreesItsAddressForTheNextClient_OnceRemoved()
    {
        await using DhcpHarness harness = await DhcpHarness.CreateAsync();
        Scope scope = await harness.NewScopeAsync("192.0.2.10", "192.0.2.11");
        scope.Exclusions = [new Exclusion(IPAddress.Parse("192.0.2.11"), IPAddress.Parse("192.0.2.11"))];
        scope.LeaseTimeDays = 0;
        scope.LeaseTimeHours = 0;
        scope.LeaseTimeMinutes = 0;

        Assert.Equal(IPAddress.Parse("192.0.2.10"), await harness.LeaseAsync(ClientA));
        Lease lease = scope.Leases.Single().Value;
        await DnsRequest.WaitUntilAsync(() => DateTime.UtcNow > lease.LeaseExpires, "the lease time to pass");
        Assert.Null(await harness.OfferAsync(DhcpHarness.Discover(ClientC)));

        int removed = 0;
        await DnsRequest.WaitUntilAsync(() => (removed += scope.RemoveExpiredLeases()) > 0, "the lease to expire");

        Assert.Equal(1, removed);
        Assert.Empty(scope.Leases);
        DhcpMessage? offer = await harness.OfferAsync(DhcpHarness.Discover(ClientB));
        Assert.Equal(IPAddress.Parse("192.0.2.10"), offer?.YourClientIpAddress);
    }

    /// <summary>
    /// The pool holds one address, which client A leases, so client B is turned away. Once A's
    /// address frees, by a RELEASE or by expiry, the next client to ask gets it straight away:
    /// B itself, another client, or B holding a reservation for that address.
    /// </summary>
    [Theory]
    [InlineData(false, ClientB, false)]
    [InlineData(true, ClientB, false)]
    [InlineData(false, ClientC, false)]
    [InlineData(true, ClientC, false)]
    [InlineData(false, ClientB, true)]
    [InlineData(true, ClientB, true)]
    public async Task AddressFreedInAFullPool_IsOfferedAtOnce(bool freedByExpiry, string asker, bool askerHasReservation)
    {
        await using DhcpHarness harness = await DhcpHarness.CreateAsync();
        Scope scope = await harness.NewScopeAsync("192.0.2.10", "192.0.2.11");
        scope.Exclusions = [new Exclusion(IPAddress.Parse("192.0.2.11"), IPAddress.Parse("192.0.2.11"))];
        if (freedByExpiry)
        {
            scope.LeaseTimeDays = 0;
            scope.LeaseTimeHours = 0;
            scope.LeaseTimeMinutes = 0;
        }

        IPAddress address = IPAddress.Parse("192.0.2.10");
        Assert.Equal(address, await harness.LeaseAsync(ClientA));
        if (askerHasReservation)
            Assert.True(scope.TryAddReservedLease(Reserved(asker, "192.0.2.10")));

        Assert.Null(await harness.OfferAsync(DhcpHarness.Discover(ClientB)));
        Assert.Null(scope.GetExistingLeaseOrOffer(DhcpHarness.Discover(ClientB)));

        if (freedByExpiry)
            await DnsRequest.WaitUntilAsync(() => scope.RemoveExpiredLeases() > 0, "the lease to expire");
        else
            Assert.Null(await harness.ExchangeAsync(DhcpHarness.Release(ClientA, address)));

        Assert.Empty(scope.Leases);
        DhcpMessage? offer = await harness.OfferAsync(DhcpHarness.Discover(asker));
        Assert.Equal(address, offer?.YourClientIpAddress);
        DhcpMessage? ack = await harness.ExchangeAsync(DhcpHarness.Request(asker, address));
        Assert.Equal(DhcpMessageType.Ack, ack?.DhcpMessageType.Type);
        Assert.Equal(askerHasReservation ? LeaseType.Reserved : LeaseType.Dynamic, scope.Leases.Single().Value.Type);
    }

    /// <summary>
    /// A client turned away from a full pool holds nothing in the scope, so its RELEASE or DECLINE
    /// of an address it was never given is ignored and leaves the lease holder's lease alone.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ClientTurnedAwayFromAFullPool_ReleaseOrDeclineIsIgnored(bool release)
    {
        await using DhcpHarness harness = await DhcpHarness.CreateAsync();
        Scope scope = await harness.NewScopeAsync("192.0.2.10", "192.0.2.11");
        scope.Exclusions = [new Exclusion(IPAddress.Parse("192.0.2.11"), IPAddress.Parse("192.0.2.11"))];
        IPAddress address = IPAddress.Parse("192.0.2.10");
        Assert.Equal(address, await harness.LeaseAsync(ClientA));
        Assert.Null(await harness.OfferAsync(DhcpHarness.Discover(ClientB)));

        DhcpMessage message = release ? DhcpHarness.Release(ClientB, address) : DhcpHarness.Decline(ClientB, address);

        Assert.Null(await harness.ExchangeAsync(message));
        Assert.Equal(address, scope.Leases.Single().Value.Address);
    }

    /// <summary>
    /// While a client's DISCOVER is still looking for an address, its placeholder offer has none.
    /// A RELEASE, DECLINE, or renewing REQUEST from the same client arriving then looks past the
    /// placeholder to the client's lease, if it has one, and the DISCOVER still gets its offer. The
    /// client with a lease holds a reserved one whose reservation was removed, which is how a
    /// DISCOVER comes to search while the client still has a lease.
    /// </summary>
    [Theory]
    [InlineData((byte)DhcpMessageType.Release, false, null)]
    [InlineData((byte)DhcpMessageType.Release, true, null)]
    [InlineData((byte)DhcpMessageType.Decline, false, null)]
    [InlineData((byte)DhcpMessageType.Decline, true, null)]
    [InlineData((byte)DhcpMessageType.Request, false, (byte)DhcpMessageType.Nak)]
    [InlineData((byte)DhcpMessageType.Request, true, (byte)DhcpMessageType.Nak)]
    public async Task MessageRacingTheClientsDiscover_SeesPastItsPlaceholderOffer(byte type, bool holdsLease, byte? expected)
    {
        await using DhcpHarness harness = await DhcpHarness.CreateAsync();
        Scope scope = await harness.NewScopeAsync("192.0.2.10", "192.0.2.20");
        IPAddress address = IPAddress.Parse(holdsLease ? "192.0.2.15" : "192.0.2.12");
        if (holdsLease)
        {
            Assert.True(scope.TryAddReservedLease(Reserved(ClientA, "192.0.2.15")));
            Assert.Equal(address, await harness.LeaseAsync(ClientA));
            Assert.True(scope.TryRemoveReservedLease(ClientA));
        }

        TaskCompletionSource searching = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource resume = new(TaskCreationOptions.RunContinuationsAsynchronously);
        scope.OfferAddressSearchStarting = () =>
        {
            searching.TrySetResult();
            return resume.Task;
        };
        Task<DhcpMessage?> discover = harness.ReplyAsync(DhcpHarness.Discover(ClientA));
        await searching.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        Assert.Equal(holdsLease ? address : null, scope.GetExistingLeaseOrOffer(DhcpHarness.Discover(ClientA))?.Address);
        DhcpMessage message = (DhcpMessageType)type switch
        {
            DhcpMessageType.Release => DhcpHarness.Release(ClientA, address),
            DhcpMessageType.Decline => DhcpHarness.Decline(ClientA, address),
            _ => DhcpHarness.Client(DhcpMessageType.Request, ClientA, [], clientAddress: address),
        };
        DhcpMessage? reply = await harness.ExchangeAsync(message);

        Assert.Equal(expected, (byte?)reply?.DhcpMessageType.Type);
        Assert.Empty(scope.Leases);

        resume.SetResult();
        DhcpMessage? offer = await discover.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.Equal(DhcpMessageType.Offer, offer?.DhcpMessageType.Type);
        Assert.Equal(offer?.YourClientIpAddress, scope.GetExistingLeaseOrOffer(DhcpHarness.Discover(ClientA))?.Address);
    }

    [Fact]
    public async Task LeaseThatHasNotExpired_IsNotRemoved()
    {
        await using DhcpHarness harness = await DhcpHarness.CreateAsync();
        Scope scope = await harness.NewScopeAsync("192.0.2.10", "192.0.2.20");
        scope.LeaseTimeHours = 1;

        await harness.LeaseAsync(ClientA);

        Assert.Equal(0, scope.RemoveExpiredLeases());
        Assert.Single(scope.Leases);
    }

    internal static Lease Reserved(string mac, string address, string? hostName = null) =>
        new(LeaseType.Reserved, hostName, DhcpMessageHardwareAddressType.Ethernet, mac, IPAddress.Parse(address), null);
}
