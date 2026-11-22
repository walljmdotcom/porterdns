using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using DnsServerCore.Dhcp;
using DnsServerCore.Dhcp.Options;
using DnsServerCore.Dns.ResourceRecords;
using TechnitiumLibrary.Net;
using TechnitiumLibrary.Net.Dns;
using TechnitiumLibrary.Net.Dns.ResourceRecords;
using Xunit;

namespace DnsServerCore.Tests.Dhcp;

/// <summary>
/// The options a client sends that change the reply: client FQDN (81) and the parameter request
/// list (55), plus the domain search option (119) the scope sends back, and how each option
/// reads off the wire.
/// </summary>
public sealed class DhcpOptionTests
{
    private const string ClientA = ScopeTests.ClientA;
    private const string Domain = "dhcp.test";

    private const int UpdateDns = (int)ClientFullyQualifiedDomainNameFlags.ShouldUpdateDns;
    private const int ServerOverrides = (int)ClientFullyQualifiedDomainNameFlags.OverrideByServer;
    private const int WireFormat = (int)ClientFullyQualifiedDomainNameFlags.EncodeUsingCanonicalWireFormat;
    private const int NoDnsUpdate = (int)ClientFullyQualifiedDomainNameFlags.NoDnsUpdate;

    /// <summary>
    /// The client FQDN the OFFER and ACK carry, which names the lease and its A record: a
    /// reservation's host name first, then the client's FQDN moved into the scope's domain, then
    /// its host name option when the FQDN is empty. The reply always asks the server to update
    /// DNS, and says the server overrode the client when the client asked to do it itself.
    /// </summary>
    [Theory]
    [InlineData(UpdateDns, "laptop", null, null, UpdateDns, "laptop.dhcp.test")]
    [InlineData(0, "laptop.dhcp.test", null, null, UpdateDns | ServerOverrides, "laptop.dhcp.test")]
    [InlineData(UpdateDns, "laptop.other.example", null, null, UpdateDns, "laptop.dhcp.test")]
    [InlineData(NoDnsUpdate, "laptop", null, null, UpdateDns | ServerOverrides, "laptop.dhcp.test")]
    [InlineData(UpdateDns | WireFormat, "laptop.dhcp.test", null, null, UpdateDns | WireFormat, "laptop.dhcp.test")]
    [InlineData(UpdateDns, "", "Host Name", null, UpdateDns, "Host-Name.dhcp.test")]
    [InlineData(UpdateDns, "laptop", "other", null, UpdateDns, "laptop.dhcp.test")]
    [InlineData(UpdateDns, "laptop", null, "printer", UpdateDns, "printer.dhcp.test")]
    public async Task ClientFqdn_NamesTheLeaseAndItsDnsRecord(
        int flags,
        string fqdn,
        string? hostName,
        string? reservedHostName,
        int replyFlags,
        string leaseName
    )
    {
        await using DhcpHarness harness = await DhcpHarness.CreateAsync();
        Scope scope = await harness.NewScopeAsync("192.0.2.10", "192.0.2.20");
        scope.DomainName = Domain;
        if (reservedHostName is not null)
            Assert.True(scope.TryAddReservedLease(ScopeTests.Reserved(ClientA, "192.0.2.15", reservedHostName)));

        ClientFullyQualifiedDomainNameOption[] option = [new((ClientFullyQualifiedDomainNameFlags)flags, 0, 0, fqdn)];
        DhcpMessage? offer = await harness.OfferAsync(DhcpHarness.Discover(ClientA, hostName, options: option));
        Assert.NotNull(offer);
        DhcpMessage? ack = await harness.ExchangeAsync(DhcpHarness.Request(ClientA, offer.YourClientIpAddress, hostName, option));
        Assert.NotNull(ack);
        Assert.Equal(DhcpMessageType.Ack, ack.DhcpMessageType.Type);

        foreach (DhcpMessage reply in new[] { offer, ack })
        {
            ClientFullyQualifiedDomainNameOption replied = DhcpHarness.OptionOf<ClientFullyQualifiedDomainNameOption>(reply);
            Assert.Equal(replyFlags, (int)replied.Flags);
            Assert.Equal(leaseName, replied.DomainName);
        }

        Lease lease = Assert.Single(scope.Leases).Value;
        Assert.Equal(leaseName, lease.HostName);
        DnsResourceRecord a = Assert.Single(harness.Dns.AuthZoneManager.GetRecords(Domain, leaseName, DnsResourceRecordType.A));
        Assert.Equal(lease.Address, ((DnsARecordData)a.RDATA).Address);
    }

    /// <summary>
    /// A client FQDN with no usable first label (empty, blank, the root, or a leading dot) asks the
    /// server to pick the name: a reservation's host name, then the client's host name option. With
    /// neither, the server has no name to give, so the OFFER and ACK leave the option out and the
    /// lease gets no name or A record. Asking for the domain name in a parameter request list takes
    /// the same path.
    /// </summary>
    [Theory]
    [InlineData(UpdateDns, "", null, null, false, null)]
    [InlineData(UpdateDns, "   ", null, null, false, null)]
    [InlineData(UpdateDns, ".", null, null, false, null)]
    [InlineData(UpdateDns, ".dhcp.test", null, null, false, null)]
    [InlineData(UpdateDns | WireFormat, "", null, null, false, null)]
    [InlineData(UpdateDns | WireFormat, ".", null, null, false, null)]
    [InlineData(NoDnsUpdate, "", null, null, false, null)]
    [InlineData(UpdateDns, "", "   ", null, false, null)]
    [InlineData(UpdateDns, "", null, "", false, null)]
    [InlineData(UpdateDns, "", null, null, true, null)]
    [InlineData(UpdateDns, ".", null, "", true, null)]
    [InlineData(UpdateDns, "", null, "printer", false, "printer.dhcp.test")]
    [InlineData(UpdateDns, ".", null, "printer", true, "printer.dhcp.test")]
    [InlineData(UpdateDns, "   ", "laptop", null, false, "laptop.dhcp.test")]
    [InlineData(UpdateDns, ".", "Host Name", null, false, "Host-Name.dhcp.test")]
    [InlineData(UpdateDns | WireFormat, ".", "laptop", null, true, "laptop.dhcp.test")]
    [InlineData(UpdateDns, ".other.example", "laptop", null, false, "laptop.dhcp.test")]
    public async Task ClientFqdnWithoutAName_TheServerPicksOneOrLeavesTheOptionOut(
        int flags,
        string fqdn,
        string? hostName,
        string? reservedHostName,
        bool requestList,
        string? leaseName
    )
    {
        await using DhcpHarness harness = await DhcpHarness.CreateAsync();
        Scope scope = await harness.NewScopeAsync("192.0.2.10", "192.0.2.20");
        scope.DomainName = Domain;
        if (reservedHostName is not null)
            Assert.True(scope.TryAddReservedLease(ScopeTests.Reserved(ClientA, "192.0.2.15", reservedHostName)));

        DhcpOption[] options = requestList
            ? [new ClientFullyQualifiedDomainNameOption((ClientFullyQualifiedDomainNameFlags)flags, 0, 0, fqdn), new ParameterRequestListOption([DhcpOptionCode.DomainName])]
            : [new ClientFullyQualifiedDomainNameOption((ClientFullyQualifiedDomainNameFlags)flags, 0, 0, fqdn)];
        DhcpMessage? offer = await harness.OfferAsync(DhcpHarness.Discover(ClientA, hostName, options: options));
        Assert.NotNull(offer);
        DhcpMessage? ack = await harness.ExchangeAsync(DhcpHarness.Request(ClientA, offer.YourClientIpAddress, hostName, options));
        Assert.NotNull(ack);
        Assert.Equal(DhcpMessageType.Ack, ack.DhcpMessageType.Type);

        foreach (DhcpMessage reply in new[] { offer, ack })
        {
            Assert.Equal(Domain, DhcpHarness.OptionOf<DomainNameOption>(reply).DomainName);
            ClientFullyQualifiedDomainNameOption? replied = reply.Options.OfType<ClientFullyQualifiedDomainNameOption>().SingleOrDefault();
            Assert.Equal(leaseName, replied?.DomainName);
        }

        Lease lease = Assert.Single(scope.Leases).Value;
        Assert.Equal(leaseName, lease.HostName);
        if (leaseName is null)
        {
            Assert.Null(harness.Dns.AuthZoneManager.GetAuthZoneInfo(Domain));
        }
        else
        {
            DnsResourceRecord a = Assert.Single(harness.Dns.AuthZoneManager.GetRecords(Domain, leaseName, DnsResourceRecordType.A));
            Assert.Equal(lease.Address, ((DnsARecordData)a.RDATA).Address);
        }
    }

    [Fact]
    public async Task ClientFqdn_IsNotAnsweredWhenTheScopeHasNoDomain()
    {
        await using DhcpHarness harness = await DhcpHarness.CreateAsync();
        Scope scope = await harness.NewScopeAsync("192.0.2.10", "192.0.2.20");
        ClientFullyQualifiedDomainNameOption[] option = [new(ClientFullyQualifiedDomainNameFlags.ShouldUpdateDns, 0, 0, "laptop")];

        DhcpMessage? offer = await harness.OfferAsync(DhcpHarness.Discover(ClientA, "hostopt", options: option));
        Assert.NotNull(offer);
        DhcpMessage? ack = await harness.ExchangeAsync(DhcpHarness.Request(ClientA, offer.YourClientIpAddress, "hostopt", option));

        Assert.NotNull(ack);
        Assert.Empty(offer.Options.OfType<ClientFullyQualifiedDomainNameOption>());
        Assert.Empty(ack.Options.OfType<ClientFullyQualifiedDomainNameOption>());
        Assert.Equal("hostopt", Assert.Single(scope.Leases).Value.HostName);
    }

    /// <summary>
    /// Without a parameter request list the reply carries the scope's everyday options. With one,
    /// it carries what the client asked for that the scope has, in the order asked, and nothing
    /// else. A subnet mask request brings the broadcast address with it.
    /// </summary>
    [Theory]
    [InlineData(null, new byte[] { 1, 28, 15, 119, 3, 6, 44, 42 })]
    [InlineData(new byte[] { 1 }, new byte[] { 1, 28 })]
    [InlineData(new byte[] { 3, 6 }, new byte[] { 3, 6 })]
    [InlineData(new byte[] { 6, 3 }, new byte[] { 6, 3 })]
    [InlineData(new byte[] { 15, 119 }, new byte[] { 15, 119 })]
    [InlineData(new byte[] { 42, 44 }, new byte[] { 42, 44 })]
    [InlineData(new byte[] { 150, 138 }, new byte[] { 150, 138 })]
    [InlineData(new byte[] { 224 }, new byte[] { 224 })]
    [InlineData(new byte[] { 2, 12, 225 }, new byte[] { })]
    public async Task ParameterRequestList_ChoosesTheOptionsInTheReply(byte[]? requested, byte[] expected)
    {
        await using DhcpHarness harness = await DhcpHarness.CreateAsync();
        Scope scope = await harness.NewScopeAsync("192.0.2.10", "192.0.2.20");
        scope.DomainName = Domain;
        scope.DomainSearchList = [Domain, "lab." + Domain];
        scope.RouterAddress = IPAddress.Parse("192.0.2.1");
        scope.DnsServers = [IPAddress.Parse("192.0.2.2")];
        scope.WinsServers = [IPAddress.Parse("192.0.2.3")];
        scope.NtpServers = [IPAddress.Parse("192.0.2.4")];
        scope.TftpServerAddresses = [IPAddress.Parse("192.0.2.5")];
        scope.CAPWAPAcIpAddresses = [IPAddress.Parse("192.0.2.6")];
        scope.GenericOptions = [new DhcpOption((DhcpOptionCode)224, [0xAB])];
        DhcpOption[] options = requested is null ? [] : [new ParameterRequestListOption(requested.Select(static code => (DhcpOptionCode)code).ToArray())];

        DhcpMessage? offer = await harness.ReplyAsync(DhcpHarness.Discover(ClientA, options: options));

        Assert.NotNull(offer);
        DhcpOptionCode[] always =
        [
            DhcpOptionCode.DhcpMessageType,
            DhcpOptionCode.ServerIdentifier,
            DhcpOptionCode.IpAddressLeaseTime,
            DhcpOptionCode.RenewalTimeValue,
            DhcpOptionCode.RebindingTimeValue,
        ];
        DhcpOptionCode[] codes = offer.Options.Select(static option => option.Code).ToArray();
        Assert.Equal(always, codes[..always.Length]);
        Assert.Equal(DhcpOptionCode.End, codes[^1]);
        Assert.Equal(expected.Select(static code => (DhcpOptionCode)code), codes[always.Length..^1]);
    }

    /// <summary>
    /// The domain search option is written as RFC 3397 sets out: DNS names, with a later name
    /// pointing back into an earlier one, offsets counted from the start of the option's value.
    /// </summary>
    [Fact]
    public async Task DomainSearch_IsWrittenAsCompressedDnsNames()
    {
        await using DhcpHarness harness = await DhcpHarness.CreateAsync();
        Scope scope = await harness.NewScopeAsync("192.0.2.10", "192.0.2.20");
        scope.DomainSearchList = [Domain, "lab." + Domain];

        DhcpMessage? offer = await harness.ReplyAsync(DhcpHarness.Discover(ClientA));

        Assert.NotNull(offer);
        DomainSearchOption search = DhcpHarness.OptionOf<DomainSearchOption>(offer);
        string[] names = [Domain, "lab." + Domain];
        Assert.Equal(names, search.SearchStrings);
        using MemoryStream stream = new();
        search.WriteTo(stream);
        byte[] expected =
        [
            119, 17,
            4, (byte)'d', (byte)'h', (byte)'c', (byte)'p', 4, (byte)'t', (byte)'e', (byte)'s', (byte)'t', 0,
            3, (byte)'l', (byte)'a', (byte)'b', 0xC0, 0,
        ];
        Assert.Equal(expected, stream.ToArray());
    }

    /// <summary>The domain search list reads back off the wire as the scope wrote it, compression included.</summary>
    [Fact]
    public async Task DomainSearch_ReadsBackFromTheWire()
    {
        await using DhcpHarness harness = await DhcpHarness.CreateAsync();
        Scope scope = await harness.NewScopeAsync("192.0.2.10", "192.0.2.20");
        string[] names = [Domain, "lab." + Domain, "other.example"];
        scope.DomainSearchList = names;

        DhcpMessage? offer = await harness.OfferAsync(DhcpHarness.Discover(ClientA));

        Assert.NotNull(offer);
        Assert.Equal(names, DhcpHarness.OptionOf<DomainSearchOption>(offer).SearchStrings);
    }

    public static TheoryData<byte> OptionCodes =>
    [
        1, 3, 6, 12, 15, 28, 43, 44, 50, 51, 54, 55, 57, 58, 59, 60, 61, 81, 119, 121, 138, 150,
    ];

    /// <summary>
    /// Every option the server reads by type writes to the same bytes after a trip through a
    /// message. Message type (53) is in every message already, and option overload (52) changes
    /// how the sname and file fields parse, so neither is listed. NTP servers (42) is read as a
    /// plain option, not by type.
    /// </summary>
    [Theory]
    [MemberData(nameof(OptionCodes))]
    public void Option_ReadsBackAsWritten(byte code)
    {
        DhcpOption option = SampleOption((DhcpOptionCode)code);

        DhcpMessage message = DhcpHarness.Client(DhcpMessageType.Discover, ClientA, [option]);

        DhcpOption parsed = Assert.Single(message.Options, candidate => candidate.Code == option.Code);
        Assert.Equal(option.GetType(), parsed.GetType());
        Assert.Equal(Bytes(option), Bytes(parsed));
    }

    /// <summary>
    /// Malformed domain search values are refused: empty, a label or pointer cut short, a name
    /// with no terminating zero, a pointer past the end, a pointer loop, and a label too long.
    /// </summary>
    [Theory]
    [InlineData(new byte[] { }, typeof(InvalidDataException))]
    [InlineData(new byte[] { 4, (byte)'d', (byte)'h' }, typeof(EndOfStreamException))]
    [InlineData(new byte[] { 1, (byte)'a' }, typeof(EndOfStreamException))]
    [InlineData(new byte[] { 1, (byte)'a', 0, 1, (byte)'b' }, typeof(EndOfStreamException))]
    [InlineData(new byte[] { 0xC0 }, typeof(EndOfStreamException))]
    [InlineData(new byte[] { 0xC0, 0x10 }, typeof(EndOfStreamException))]
    [InlineData(new byte[] { 1, (byte)'a', 0xC0, 0x05 }, typeof(EndOfStreamException))]
    [InlineData(new byte[] { 0xC0, 0x00 }, typeof(DnsClientException))]
    [InlineData(new byte[] { 1, (byte)'a', 0, 0xC0, 0x03 }, typeof(DnsClientException))]
    [InlineData(new byte[] { 64, 0 }, typeof(DnsClientException))]
    public void DomainSearch_RefusesAMalformedValue(byte[] value, Type expected)
    {
        Assert.Throws(expected, () => ParseOption(DhcpOptionCode.DomainSearch, value));
    }

    /// <summary>A CAPWAP access controller list is whole IPv4 addresses, at least one.</summary>
    [Theory]
    [InlineData(new byte[] { })]
    [InlineData(new byte[] { 192, 0, 2 })]
    [InlineData(new byte[] { 192, 0, 2, 6, 192 })]
    [InlineData(new byte[] { 192, 0, 2, 6, 192, 0, 2 })]
    public void CapwapAccessControllers_RefusesAMalformedValue(byte[] value)
    {
        Assert.Throws<InvalidDataException>(() => ParseOption(DhcpOptionCode.CAPWAPAccessControllerAddresses, value));
    }

    [Theory]
    [InlineData(new byte[] { 0 }, new string[] { "" })]
    [InlineData(new byte[] { 1, (byte)'a', 0 }, new string[] { "a" })]
    [InlineData(new byte[] { 1, (byte)'a', 0, 1, (byte)'b', 0xC0, 0x00 }, new string[] { "a", "b.a" })]
    public void DomainSearch_ReadsAWellFormedValue(byte[] value, string[] names)
    {
        DomainSearchOption option = Assert.IsType<DomainSearchOption>(ParseOption(DhcpOptionCode.DomainSearch, value));

        Assert.Equal(names, option.SearchStrings);
    }

    private static DhcpOption ParseOption(DhcpOptionCode code, byte[] value)
    {
        using MemoryStream stream = new([(byte)code, (byte)value.Length, .. value]);
        DhcpOption option = DhcpOption.Parse(stream);
        option.ParseOptionValue();
        return option;
    }

    private static byte[] Bytes(DhcpOption option)
    {
        using MemoryStream stream = new();
        option.WriteTo(stream);
        return stream.ToArray();
    }

    private static DhcpOption SampleOption(DhcpOptionCode code) => code switch
    {
        DhcpOptionCode.SubnetMask => new SubnetMaskOption(IPAddress.Parse("255.255.255.0")),
        DhcpOptionCode.Router => new RouterOption([IPAddress.Parse("192.0.2.1"), IPAddress.Parse("192.0.2.2")]),
        DhcpOptionCode.DomainNameServer => new DomainNameServerOption([IPAddress.Parse("192.0.2.3")]),
        DhcpOptionCode.HostName => new HostNameOption("laptop"),
        DhcpOptionCode.DomainName => new DomainNameOption(Domain),
        DhcpOptionCode.BroadcastAddress => new BroadcastAddressOption(IPAddress.Parse("192.0.2.255")),
        DhcpOptionCode.VendorSpecificInformation => new VendorSpecificInformationOption([1, 2, 0xAB]),
        DhcpOptionCode.NetBiosOverTcpIpNameServer => new NetBiosNameServerOption([IPAddress.Parse("192.0.2.5")]),
        DhcpOptionCode.RequestedIpAddress => new RequestedIpAddressOption(IPAddress.Parse("192.0.2.10")),
        DhcpOptionCode.IpAddressLeaseTime => new IpAddressLeaseTimeOption(86400),
        DhcpOptionCode.ServerIdentifier => new ServerIdentifierOption(DhcpHarness.ServerAddress),
        DhcpOptionCode.ParameterRequestList => new ParameterRequestListOption(
            [DhcpOptionCode.SubnetMask, DhcpOptionCode.DomainSearch]
        ),
        DhcpOptionCode.MaximumDhcpMessageSize => new MaximumDhcpMessageSizeOption(1500),
        DhcpOptionCode.RenewalTimeValue => new RenewalTimeValueOption(43200),
        DhcpOptionCode.RebindingTimeValue => new RebindingTimeValueOption(75600),
        DhcpOptionCode.VendorClassIdentifier => new VendorClassIdentifierOption("MSFT 5.0"),
        DhcpOptionCode.ClientIdentifier => new ClientIdentifierOption(1, [0x00, 0x11, 0x22, 0x33, 0x44, 0x0A]),
        DhcpOptionCode.ClientFullyQualifiedDomainName => new ClientFullyQualifiedDomainNameOption(
            (ClientFullyQualifiedDomainNameFlags)(UpdateDns | WireFormat),
            0,
            0,
            "laptop." + Domain
        ),
        DhcpOptionCode.DomainSearch => new DomainSearchOption([Domain, "lab." + Domain, "other.example"]),
        DhcpOptionCode.ClasslessStaticRoute => new ClasslessStaticRouteOption(
            [Route("10.0.0.0", 8, "192.0.2.1"), Route("198.51.100.0", 24, "192.0.2.2")]
        ),
        DhcpOptionCode.CAPWAPAccessControllerAddresses => new CAPWAPAccessControllerOption(
            [IPAddress.Parse("192.0.2.6"), IPAddress.Parse("192.0.2.7")]
        ),
        DhcpOptionCode.TftpServerAddress => new TftpServerAddressOption([IPAddress.Parse("192.0.2.8")]),
        _ => throw new ArgumentOutOfRangeException(nameof(code)),
    };

    private static ClasslessStaticRouteOption.Route Route(string destination, int prefixLength, string router) =>
        new(IPAddress.Parse(destination), IPAddressExtensions.GetSubnetMask(prefixLength), IPAddress.Parse(router));
}
