using System;
using System.Linq;
using System.Net;
using DnsServerCore.Dns;
using TechnitiumLibrary.Net.Dns;
using Xunit;

namespace DnsServerCore.Tests;

/// <summary>The per-client query counts the rate limit samples, summed into networks.</summary>
public sealed class ClientQueryRatesTests
{
    private const DnsTransportProtocol Udp = DnsTransportProtocol.Udp;
    private const DnsTransportProtocol Tcp = DnsTransportProtocol.Tcp;

    /// <summary>
    /// Queries as (address, protocol, minutes ago), the minutes sampled, and each network's UDP and other count. A
    /// single address's network prints as the address.
    /// </summary>
    public static TheoryData<string, (string Address, DnsTransportProtocol Protocol, int MinutesAgo)[], int, string[]>
        Cases() => new()
    {
        {
            "every address in a network adds to the network",
            [("192.0.2.1", Udp, 0), ("192.0.2.1", Udp, 0), ("192.0.2.2", Tcp, 0), ("192.0.2.3", Udp, 1)],
            2,
            ["192.0.2.0/24 3/1", "192.0.2.1 2/0", "192.0.2.2 0/1", "192.0.2.3 1/0"]
        },
        {
            "networks apart stay apart",
            [("192.0.2.1", Udp, 0), ("198.51.100.1", Udp, 0)],
            2,
            ["192.0.2.0/24 1/0", "192.0.2.1 1/0", "198.51.100.0/24 1/0", "198.51.100.1 1/0"]
        },
        {
            "every protocol but UDP counts as the other",
            [
                ("192.0.2.1", DnsTransportProtocol.Tls, 0), ("192.0.2.1", DnsTransportProtocol.Https, 0),
                ("192.0.2.1", DnsTransportProtocol.Quic, 0),
            ],
            2,
            ["192.0.2.0/24 0/3", "192.0.2.1 0/3"]
        },
        {
            "a mapped IPv4 address counts as the IPv4 address",
            [("::ffff:192.0.2.5", Udp, 0), ("192.0.2.5", Udp, 0)],
            2,
            ["192.0.2.0/24 2/0", "192.0.2.5 2/0"]
        },
        {
            "IPv6 addresses add to their /64 and /56",
            [("2001:db8::1", Udp, 0), ("2001:db8::2", Udp, 0), ("2001:db8:0:1::1", Tcp, 0)],
            2,
            [
                "2001:db8:0:1::/64 0/1", "2001:db8:0:1::1 0/1", "2001:db8::/56 2/1", "2001:db8::/64 2/0",
                "2001:db8::1 1/0", "2001:db8::2 1/0",
            ]
        },
        {
            "minutes before the sample are left out",
            [("192.0.2.1", Udp, 10), ("192.0.2.1", Udp, 3)],
            5,
            ["192.0.2.0/24 1/0", "192.0.2.1 1/0"]
        },
        {
            "a minute's counts are gone once the same minute an hour on starts",
            [("192.0.2.1", Udp, 60), ("192.0.2.2", Udp, 0)],
            2,
            ["192.0.2.0/24 1/0", "192.0.2.2 1/0"]
        },
        {
            "no queries, no networks",
            [],
            5,
            []
        },
    };

    [Theory]
    [MemberData(nameof(Cases))]
    public void Latest_SumsEachNetworksQueries_OverTheSampledMinutes(
        string because,
        (string Address, DnsTransportProtocol Protocol, int MinutesAgo)[] queries,
        int minutes,
        string[] expected
    )
    {
        ClientQueryRates rates = new();
        DateTime now = DateTime.UtcNow;
        foreach ((string address, DnsTransportProtocol protocol, int minutesAgo) in queries)
            rates.Add(now.AddMinutes(-minutesAgo), IPAddress.Parse(address), protocol);

        string[] actual =
        [
            .. rates.Latest(minutes, [32, 24], [128, 64, 56])
                .Select(static pair => pair.Key + " " + pair.Value.Item1 + "/" + pair.Value.Item2)
                .Order(StringComparer.Ordinal),
        ];

        Assert.True(expected.SequenceEqual(actual), because + ": " + string.Join(", ", actual));
    }
}
