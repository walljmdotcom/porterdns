using System;
using System.Net;
using DnsServerCore.Dns;
using TechnitiumLibrary.Net;
using Xunit;

namespace DnsServerCore.Tests;

/// <summary>
/// The rate limit's client subnet key, checked against the <see cref="NetworkAddress"/> keys it replaced.
/// </summary>
public sealed class ClientSubnetTests
{
    public static TheoryData<string, byte, string, byte, bool> Pairs() => new()
    {
        { "192.0.2.1", 32, "192.0.2.1", 32, true },
        { "192.0.2.1", 32, "192.0.2.2", 32, false },
        { "192.0.2.1", 24, "192.0.2.200", 24, true },
        { "192.0.2.1", 24, "192.0.3.1", 24, false },
        { "192.0.2.1", 24, "192.0.2.1", 32, false },
        { "192.0.2.1", 23, "192.0.3.1", 23, true },
        { "192.0.2.1", 25, "192.0.2.129", 25, false },
        { "10.1.2.3", 0, "172.16.0.1", 0, true },
        { "2001:db8::1", 128, "2001:db8::1", 128, true },
        { "2001:db8::1", 128, "2001:db8::2", 128, false },
        { "2001:db8::1", 64, "2001:db8::ffff", 64, true },
        { "2001:db8:0:1::1", 64, "2001:db8:0:2::1", 64, false },
        { "2001:db8::1", 56, "2001:db8:0:ff::1", 56, true },
        { "2001:db8:0:80::", 57, "2001:db8::", 57, false },
        { "2001:db8::1", 0, "::", 0, true },
        // NetworkAddress keeps the scope only where it keeps the whole address, at /128.
        { "fe80::1%2", 128, "fe80::1%3", 128, false },
        { "fe80::1%2", 64, "fe80::1%3", 64, true },
        // A mapped IPv4 address stays IPv6.
        { "::ffff:192.0.2.1", 128, "192.0.2.1", 32, false },
        { "::ffff:192.0.2.1", 120, "::ffff:192.0.2.9", 120, true },
        { "0.0.0.0", 0, "::", 0, false },
    };

    [Theory]
    [MemberData(nameof(Pairs))]
    public void Equality_MatchesNetworkAddress(string a, byte aPrefix, string b, byte bPrefix, bool equal)
    {
        ClientSubnet first = ClientSubnet.Create(IPAddress.Parse(a), aPrefix);
        ClientSubnet second = ClientSubnet.Create(IPAddress.Parse(b), bPrefix);
        bool networkAddressesEqual =
            new NetworkAddress(IPAddress.Parse(a), aPrefix).Equals(new NetworkAddress(IPAddress.Parse(b), bPrefix));

        Assert.Equal((equal, equal), (first.Equals(second), networkAddressesEqual));
        if (equal)
            Assert.Equal(first.GetHashCode(), second.GetHashCode());
    }

    [Theory]
    [InlineData("192.0.2.77", 32)]
    [InlineData("192.0.2.77", 24)]
    [InlineData("192.0.2.77", 0)]
    [InlineData("2001:db8:1:2:3:4:5:6", 128)]
    [InlineData("2001:db8:1:2:3:4:5:6", 64)]
    [InlineData("2001:db8:1:2:3:4:5:6", 57)]
    [InlineData("fe80::1%4", 128)]
    [InlineData("::ffff:192.0.2.1", 96)]
    public void ToNetworkAddress_GivesTheNetworkAddressOfTheSameAddressAndPrefix(string address, byte prefix)
    {
        NetworkAddress expected = new(IPAddress.Parse(address), prefix);

        NetworkAddress actual = ClientSubnet.Create(IPAddress.Parse(address), prefix).ToNetworkAddress();

        Assert.Equal(expected, actual);
        Assert.Equal(expected.ToString(), actual.ToString());
        Assert.Equal(expected.AddressFamily, ClientSubnet.Create(IPAddress.Parse(address), prefix).AddressFamily);
    }

    [Theory]
    [InlineData("192.0.2.1", 33)]
    [InlineData("2001:db8::1", 129)]
    public void PrefixLongerThanTheAddress_Throws(string address, byte prefix)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new NetworkAddress(IPAddress.Parse(address), prefix));
        Assert.Throws<ArgumentOutOfRangeException>(() => ClientSubnet.Create(IPAddress.Parse(address), prefix));
    }

    [Fact]
    public void Create_AllocatesNothing()
    {
        IPAddress ipv4 = IPAddress.Parse("192.0.2.1");
        IPAddress ipv6 = IPAddress.Parse("2001:db8::1");
        int once = ClientSubnet.Create(ipv4, 24).GetHashCode() + ClientSubnet.Create(ipv6, 56).GetHashCode();

        int hash = 0;
        long allocated = Allocations.LowestOf(
            () =>
            {
                hash = 0;
                for (int i = 0; i < 1000; i++)
                    hash += ClientSubnet.Create(ipv4, 24).GetHashCode() + ClientSubnet.Create(ipv6, 56).GetHashCode();
            }
        );

        Assert.Equal(0, allocated);
        Assert.Equal(unchecked(once * 1000), hash);
    }
}
