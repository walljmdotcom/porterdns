using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using DnsServerCore.Dhcp;
using DnsServerCore.Dhcp.Options;
using DnsServerCore.Dns.ResourceRecords;
using DnsServerCore.Tests.Blocking;
using TechnitiumLibrary.Net.Dns;
using TechnitiumLibrary.Net.Dns.ResourceRecords;
using Xunit;

namespace DnsServerCore.Tests.Dhcp;

public enum ScopeChange
{
    AddressExcluded,
    ReservationRemoved,
    ReservationMoved,
}

/// <summary>
/// Each DHCP message type through the server's message processing: which scope answers, what it
/// replies, and what the reply does to the scope's leases.
/// </summary>
public sealed class DhcpServerTests
{
    private const string ClientA = ScopeTests.ClientA;
    private const string ClientB = ScopeTests.ClientB;
    private const byte Ack = (byte)DhcpMessageType.Ack;
    private const byte Nak = (byte)DhcpMessageType.Nak;

    private static readonly IPAddress First = IPAddress.Parse("192.0.2.10");

    [Fact]
    public async Task Discover_GetsAnOfferEchoingTheRequest_AndLeasesNothingYet()
    {
        await using DhcpHarness harness = await DhcpHarness.CreateAsync();
        Scope scope = await harness.NewScopeAsync("192.0.2.10", "192.0.2.20");
        DhcpMessage discover = DhcpHarness.Discover(ClientA);

        DhcpMessage? offer = await harness.ExchangeAsync(discover);

        Assert.NotNull(offer);
        Assert.Equal(DhcpMessageOpCode.BootReply, offer.OpCode);
        Assert.Equal(DhcpMessageType.Offer, offer.DhcpMessageType.Type);
        Assert.Equal(discover.TransactionId, offer.TransactionId);
        Assert.Equal(DhcpMessageFlags.Broadcast, offer.Flags);
        Assert.Equal(discover.ClientHardwareAddress, offer.ClientHardwareAddress);
        Assert.Equal(First, offer.YourClientIpAddress);
        Assert.Equal(DhcpHarness.ServerAddress, offer.NextServerIpAddress);
        Assert.Equal(DhcpHarness.ServerAddress, offer.ServerIdentifier.Address);
        Assert.Empty(scope.Leases);
    }

    /// <summary>
    /// A DISCOVER naming a server host name or boot file gets an offer only from a scope with the
    /// same one, and only a scope on the interface it arrived on answers it.
    /// </summary>
    [Theory]
    [InlineData(null, null, null, null, DhcpHarness.InterfaceIndex, true)]
    [InlineData(null, null, null, null, DhcpHarness.InterfaceIndex + 1, false)]
    [InlineData(null, null, "boot", null, DhcpHarness.InterfaceIndex, false)]
    [InlineData("boot", null, "boot", null, DhcpHarness.InterfaceIndex, true)]
    [InlineData("boot", null, "other", null, DhcpHarness.InterfaceIndex, false)]
    [InlineData(null, null, null, "pxelinux.0", DhcpHarness.InterfaceIndex, false)]
    [InlineData(null, "pxelinux.0", null, "pxelinux.0", DhcpHarness.InterfaceIndex, true)]
    [InlineData("boot", "pxelinux.0", null, null, DhcpHarness.InterfaceIndex, true)]
    public async Task Discover_IsAnsweredOnlyByAMatchingScope(
        string? scopeServerHostName,
        string? scopeBootFileName,
        string? serverHostName,
        string? bootFileName,
        int interfaceIndex,
        bool offered
    )
    {
        await using DhcpHarness harness = await DhcpHarness.CreateAsync();
        Scope scope = await harness.NewScopeAsync("192.0.2.10", "192.0.2.20");
        scope.ServerHostName = scopeServerHostName;
        scope.BootFileName = scopeBootFileName;
        DhcpMessage discover = DhcpHarness.Client(DhcpMessageType.Discover, ClientA, [], serverHostName: serverHostName, bootFileName: bootFileName);

        DhcpMessage? offer = await harness.ExchangeAsync(discover, interfaceIndex);

        Assert.Equal(offered, offer is not null);
        if (offer is not null)
        {
            Assert.Equal(scopeServerHostName, offer.ServerHostName);
            Assert.Equal(scopeBootFileName, offer.BootFileName);
        }
    }

    [Fact]
    public async Task RelayedDiscover_GetsAnOfferFromTheScopeForTheRelayNetwork()
    {
        await using DhcpHarness harness = await DhcpHarness.CreateAsync();
        await harness.NewScopeAsync("192.0.2.10", "192.0.2.20", behindRelay: true);
        IPAddress relay = IPAddress.Parse("192.0.2.254");

        DhcpMessage? offer = await harness.ExchangeAsync(DhcpHarness.Client(DhcpMessageType.Discover, ClientA, [], relayAgent: relay));

        Assert.NotNull(offer);
        Assert.Equal(First, offer.YourClientIpAddress);
        Assert.Equal(relay, offer.RelayAgentIpAddress);
        Assert.Equal(DhcpHarness.ServerAddress, offer.ServerIdentifier.Address);
    }

    [Fact]
    public async Task RequestForTheOffer_GetsAnAckAndCommitsTheLease()
    {
        await using DhcpHarness harness = await DhcpHarness.CreateAsync();
        Scope scope = await harness.NewScopeAsync("192.0.2.10", "192.0.2.20");
        scope.LeaseTimeDays = 0;
        scope.LeaseTimeHours = 1;
        Assert.NotNull(await harness.OfferAsync(DhcpHarness.Discover(ClientA)));

        DhcpMessage? ack = await harness.ExchangeAsync(DhcpHarness.Request(ClientA, First, "laptop"));

        Assert.NotNull(ack);
        Assert.Equal(DhcpMessageType.Ack, ack.DhcpMessageType.Type);
        Assert.Equal(First, ack.YourClientIpAddress);
        Assert.Equal(3600u, DhcpHarness.OptionOf<IpAddressLeaseTimeOption>(ack).LeaseTime);
        Assert.Equal(1800u, DhcpHarness.OptionOf<RenewalTimeValueOption>(ack).T1Interval);
        Assert.Equal(3150u, DhcpHarness.OptionOf<RebindingTimeValueOption>(ack).T2Interval);
        Lease lease = Assert.Single(scope.Leases).Value;
        Assert.Equal(First, lease.Address);
        Assert.Equal("laptop", lease.HostName);
    }

    /// <summary>
    /// A REQUEST in each client state RFC 2131 describes, from a client that holds a lease on
    /// 192.0.2.10 or holds nothing: selecting (server identifier and requested address),
    /// init-reboot (requested address only), and renewing (client address only). The server
    /// acknowledges the client's own address, refuses any other, and stays quiet when the request
    /// is for another server or lacks what its state requires.
    /// </summary>
    [Theory]
    [InlineData(true, "192.0.2.10", null, null, Ack)]
    [InlineData(true, "192.0.2.11", null, null, Nak)]
    [InlineData(true, null, "192.0.2.10", null, Ack)]
    [InlineData(true, null, "192.0.2.12", null, Nak)]
    [InlineData(true, null, "192.0.2.10", "192.0.2.1", Ack)]
    [InlineData(true, null, "192.0.2.12", "192.0.2.1", Nak)]
    [InlineData(true, null, "192.0.2.10", "192.0.2.2", null)]
    [InlineData(true, null, null, "192.0.2.1", null)]
    [InlineData(true, null, null, null, null)]
    [InlineData(false, "192.0.2.10", null, null, Nak)]
    [InlineData(false, null, "192.0.2.10", null, Nak)]
    [InlineData(false, null, "192.0.2.10", "192.0.2.1", Nak)]
    public async Task Request_IsAckedOnlyForTheClientsOwnAddress(
        bool leased,
        string? clientAddress,
        string? requested,
        string? serverIdentifier,
        byte? expected
    )
    {
        await using DhcpHarness harness = await DhcpHarness.CreateAsync();
        Scope scope = await harness.NewScopeAsync("192.0.2.10", "192.0.2.20");
        if (leased)
            Assert.Equal(First, await harness.LeaseAsync(ClientA));

        List<DhcpOption> options = [];
        if (requested is not null)
            options.Add(new RequestedIpAddressOption(IPAddress.Parse(requested)));
        if (serverIdentifier is not null)
            options.Add(new ServerIdentifierOption(IPAddress.Parse(serverIdentifier)));

        DhcpMessage request = DhcpHarness.Client(
            DhcpMessageType.Request,
            ClientA,
            options,
            clientAddress: clientAddress is null ? null : IPAddress.Parse(clientAddress)
        );

        DhcpMessage? reply = await harness.ExchangeAsync(request);

        Assert.Equal(expected, (byte?)reply?.DhcpMessageType.Type);
        if (reply is not null)
        {
            Assert.Equal(expected == Ack ? First : IPAddress.Any, reply.YourClientIpAddress);
            Assert.Equal(DhcpHarness.ServerAddress, reply.ServerIdentifier.Address);
        }

        IPAddress[] leases = leased ? [First] : [];
        Assert.Equal(leases, scope.Leases.Values.Select(static lease => lease.Address));
    }

    /// <summary>
    /// A client renewing a lease the scope would no longer give it is refused and loses the lease,
    /// so its next DISCOVER starts over.
    /// </summary>
    [Theory]
    [InlineData(ScopeChange.AddressExcluded)]
    [InlineData(ScopeChange.ReservationRemoved)]
    [InlineData(ScopeChange.ReservationMoved)]
    public async Task Renewal_AfterTheScopeChanged_GetsANakAndLosesTheLease(ScopeChange change)
    {
        await using DhcpHarness harness = await DhcpHarness.CreateAsync();
        Scope scope = await harness.NewScopeAsync("192.0.2.10", "192.0.2.20");
        if (change != ScopeChange.AddressExcluded)
            Assert.True(scope.TryAddReservedLease(ScopeTests.Reserved(ClientA, "192.0.2.15")));

        IPAddress? address = await harness.LeaseAsync(ClientA);
        Assert.NotNull(address);

        switch (change)
        {
            case ScopeChange.AddressExcluded:
                scope.Exclusions = [new Exclusion(address, address)];
                break;

            case ScopeChange.ReservationRemoved:
                Assert.True(scope.TryRemoveReservedLease(ClientA));
                break;

            case ScopeChange.ReservationMoved:
                Assert.True(scope.TryRemoveReservedLease(ClientA));
                Assert.True(scope.TryAddReservedLease(ScopeTests.Reserved(ClientA, "192.0.2.16")));
                break;
        }

        DhcpMessage? reply = await harness.ExchangeAsync(DhcpHarness.Client(DhcpMessageType.Request, ClientA, [], clientAddress: address));

        Assert.Equal(DhcpMessageType.Nak, reply?.DhcpMessageType.Type);
        Assert.Empty(scope.Leases);
    }

    /// <summary>A RELEASE ends the lease only when it names this server and the client's own address.</summary>
    [Theory]
    [InlineData("192.0.2.10", "192.0.2.1", true)]
    [InlineData("192.0.2.11", "192.0.2.1", false)]
    [InlineData("192.0.2.10", "192.0.2.2", false)]
    [InlineData("192.0.2.10", null, false)]
    public async Task Release_EndsTheLeaseOnlyForThisServerAndTheClientsAddress(
        string clientAddress,
        string? serverIdentifier,
        bool released
    )
    {
        await using DhcpHarness harness = await DhcpHarness.CreateAsync();
        Scope scope = await harness.NewScopeAsync("192.0.2.10", "192.0.2.20");
        Assert.Equal(First, await harness.LeaseAsync(ClientA));
        DhcpOption[] options = serverIdentifier is null ? [] : [new ServerIdentifierOption(IPAddress.Parse(serverIdentifier))];

        DhcpMessage? reply = await harness.ExchangeAsync(
            DhcpHarness.Client(DhcpMessageType.Release, ClientA, options, clientAddress: IPAddress.Parse(clientAddress))
        );

        Assert.Null(reply);
        Assert.Equal(released, scope.Leases.Count == 0);
    }

    /// <summary>
    /// A DECLINE, sent when the client finds its address already in use, ends the lease only when
    /// it names this server and the address the client was given, and only then holds the address.
    /// </summary>
    [Theory]
    [InlineData("192.0.2.10", "192.0.2.1", true)]
    [InlineData("192.0.2.12", "192.0.2.1", false)]
    [InlineData("192.0.2.10", "192.0.2.2", false)]
    [InlineData(null, "192.0.2.1", false)]
    public async Task Decline_EndsTheLeaseOnlyForThisServerAndTheClientsAddress(
        string? requested,
        string serverIdentifier,
        bool removed
    )
    {
        await using DhcpHarness harness = await DhcpHarness.CreateAsync();
        Scope scope = await harness.NewScopeAsync("192.0.2.10", "192.0.2.20");
        Assert.Equal(First, await harness.LeaseAsync(ClientA));
        List<DhcpOption> options = [new ServerIdentifierOption(IPAddress.Parse(serverIdentifier))];
        if (requested is not null)
            options.Add(new RequestedIpAddressOption(IPAddress.Parse(requested)));

        DhcpMessage? reply = await harness.ExchangeAsync(DhcpHarness.Client(DhcpMessageType.Decline, ClientA, options));

        Assert.Null(reply);
        Assert.Equal(removed, scope.Leases.Count == 0);
        Assert.Equal(removed, scope.DeclinedAddresses.Count == 1);
    }

    /// <summary>
    /// A DECLINE ends the client's offer or lease and keeps the address out of the pool for a day,
    /// so the next DISCOVER asking for it, from that client or another, is offered another address.
    /// </summary>
    [Theory]
    [InlineData(true, ClientA)]
    [InlineData(true, ClientB)]
    [InlineData(false, ClientA)]
    [InlineData(false, ClientB)]
    public async Task Decline_KeepsTheAddressOutOfThePool(bool leased, string nextClient)
    {
        await using DhcpHarness harness = await DhcpHarness.CreateAsync();
        Scope scope = await harness.NewScopeAsync("192.0.2.10", "192.0.2.20");
        if (leased)
            Assert.Equal(First, await harness.LeaseAsync(ClientA));
        else
            Assert.Equal(First, (await harness.OfferAsync(DhcpHarness.Discover(ClientA)))?.YourClientIpAddress);

        Assert.Null(await harness.ExchangeAsync(DhcpHarness.Decline(ClientA, First)));

        Assert.Empty(scope.Leases);
        Assert.Null(scope.GetExistingLeaseOrOffer(DhcpHarness.Discover(ClientA)));
        KeyValuePair<IPAddress, DateTime> declined = Assert.Single(scope.DeclinedAddresses);
        Assert.Equal(First, declined.Key);
        Assert.InRange(declined.Value, DateTime.UtcNow.AddHours(23), DateTime.UtcNow.AddDays(1));
        DhcpMessage? offer = await harness.OfferAsync(DhcpHarness.Discover(nextClient, requested: "192.0.2.10"));
        Assert.Equal(IPAddress.Parse("192.0.2.11"), offer?.YourClientIpAddress);
    }

    /// <summary>
    /// A declined address comes back to the pool when its probation ends, or at once when an admin
    /// clears it. Until then a pool with no other address turns clients away.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeclinedAddress_ReturnsWhenItsProbationEndsOrAnAdminClearsIt(bool byAdmin)
    {
        await using DhcpHarness harness = await DhcpHarness.CreateAsync();
        Scope scope = await harness.NewScopeAsync("192.0.2.10", "192.0.2.11");
        scope.Exclusions = [new Exclusion(IPAddress.Parse("192.0.2.11"), IPAddress.Parse("192.0.2.11"))];
        if (!byAdmin)
            scope.DeclineProbation = TimeSpan.FromSeconds(2);

        Assert.Equal(First, await harness.LeaseAsync(ClientA));
        Assert.Null(await harness.ExchangeAsync(DhcpHarness.Decline(ClientA, First)));
        Assert.Null(await harness.OfferAsync(DhcpHarness.Discover(ClientB)));

        if (byAdmin)
        {
            Assert.True(scope.TryRemoveDeclinedAddress(First));
        }
        else
        {
            await DnsRequest.WaitUntilAsync(
                () =>
                {
                    scope.RemoveExpiredDeclines();
                    return scope.DeclinedAddresses.Count == 0;
                },
                "the declined address's probation to end"
            );
        }

        Assert.Empty(scope.DeclinedAddresses);
        Assert.Equal(First, (await harness.OfferAsync(DhcpHarness.Discover(ClientB)))?.YourClientIpAddress);
    }

    [Fact]
    public async Task Inform_GetsAnAckWithConfigurationButNoLease_AndAddsItsHostNameToDns()
    {
        await using DhcpHarness harness = await DhcpHarness.CreateAsync();
        Scope scope = await harness.NewScopeAsync("192.0.2.10", "192.0.2.20");
        scope.DomainName = "dhcp.test";
        scope.RouterAddress = DhcpHarness.ServerAddress;
        IPAddress address = IPAddress.Parse("192.0.2.15");

        DhcpMessage? ack = await harness.ExchangeAsync(
            DhcpHarness.Client(DhcpMessageType.Inform, ClientA, [new HostNameOption("desk")], clientAddress: address)
        );

        Assert.NotNull(ack);
        Assert.Equal(DhcpMessageType.Ack, ack.DhcpMessageType.Type);
        Assert.Equal(IPAddress.Any, ack.YourClientIpAddress);
        Assert.Equal(address, ack.ClientIpAddress);
        Assert.Equal([DhcpHarness.ServerAddress], DhcpHarness.OptionOf<RouterOption>(ack).Addresses);
        Assert.Empty(ack.Options.OfType<IpAddressLeaseTimeOption>());
        Assert.Empty(scope.Leases);
        DnsResourceRecord a = Assert.Single(harness.Dns.AuthZoneManager.GetRecords("dhcp.test", "desk.dhcp.test", DnsResourceRecordType.A));
        Assert.Equal(address, ((DnsARecordData)a.RDATA).Address);
    }

    [Fact]
    public async Task Inform_FromAnAddressOutsideEveryScope_IsIgnored()
    {
        await using DhcpHarness harness = await DhcpHarness.CreateAsync();
        await harness.NewScopeAsync("192.0.2.10", "192.0.2.20");

        DhcpMessage? reply = await harness.ExchangeAsync(
            DhcpHarness.Client(DhcpMessageType.Inform, ClientB, [], clientAddress: IPAddress.Parse("192.0.2.50"))
        );

        Assert.Null(reply);
    }
}
