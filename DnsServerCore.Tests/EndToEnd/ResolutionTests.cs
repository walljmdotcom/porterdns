using System;
using System.Net;
using System.Threading.Tasks;
using TechnitiumLibrary.Net.Dns;
using TechnitiumLibrary.Net.Dns.ResourceRecords;
using Xunit;

namespace DnsServerCore.Tests.EndToEnd;

/// <summary>
/// Answers from a local primary zone, from the upstream, and from the cache, over UDP and TCP.
/// </summary>
public sealed class ResolutionTests : IClassFixture<ResolutionTests.Running>
{
    private const string Zone = "lan.example";

    private readonly LoopbackServer _harness;

    public ResolutionTests(Running running)
    {
        _harness = running.Harness;
    }

    private FakeUpstream Upstream => _harness.Upstream;

    [Theory]
    [InlineData(DnsTransportProtocol.Udp)]
    [InlineData(DnsTransportProtocol.Tcp)]
    public async Task LocalZoneRecord_IsAnsweredAuthoritativelyWithoutTheUpstream(DnsTransportProtocol protocol)
    {
        DnsDatagram response = await _harness.QueryAsync("host." + Zone, protocol: protocol);

        Assert.Equal(DnsResponseCode.NoError, response.RCODE);
        Assert.True(response.AuthoritativeAnswer);
        Assert.Equal(IPAddress.Parse("192.168.1.10"), AddressOf(Assert.Single(response.Answer)));
        Assert.Equal(0, Upstream.QueriesFor("host." + Zone));
    }

    [Fact]
    public async Task MissingNameInLocalZone_IsNxDomainWithTheZoneSoa()
    {
        DnsDatagram response = await _harness.QueryAsync("nothing." + Zone);

        Assert.Equal(DnsResponseCode.NxDomain, response.RCODE);
        Assert.True(response.AuthoritativeAnswer);
        Assert.Empty(response.Answer);
        DnsResourceRecord soa = Assert.Single(response.Authority);
        Assert.Equal(DnsResourceRecordType.SOA, soa.Type);
        Assert.Equal(Zone, soa.Name);
        Assert.Equal(0, Upstream.QueriesFor("nothing." + Zone));
    }

    [Theory]
    [InlineData(DnsTransportProtocol.Udp, "forwarded-udp.example")]
    [InlineData(DnsTransportProtocol.Tcp, "forwarded-tcp.example")]
    public async Task NameOutsideLocalZones_IsForwardedToTheUpstream(DnsTransportProtocol protocol, string name)
    {
        Upstream.SetAddress(name, "198.51.100.1");

        DnsDatagram response = await _harness.QueryAsync(name, protocol: protocol);

        Assert.Equal(DnsResponseCode.NoError, response.RCODE);
        Assert.False(response.AuthoritativeAnswer);
        Assert.True(response.RecursionAvailable);
        Assert.Equal(IPAddress.Parse("198.51.100.1"), AddressOf(Assert.Single(response.Answer)));
        Assert.Equal(1, Upstream.QueriesFor(name));
    }

    [Fact]
    public async Task SecondIdenticalQuery_IsServedFromTheCache()
    {
        const string name = "cached.example";
        Upstream.SetAddress(name, "198.51.100.2", ttl: 3600);

        DnsDatagram first = await _harness.QueryAsync(name);
        DnsDatagram second = await _harness.QueryAsync(name);

        Assert.Equal(IPAddress.Parse("198.51.100.2"), AddressOf(Assert.Single(first.Answer)));
        Assert.Equal(IPAddress.Parse("198.51.100.2"), AddressOf(Assert.Single(second.Answer)));
        Assert.Equal(1, Upstream.QueriesFor(name));
        Assert.True(second.Answer[0].TTL <= 3600);
    }

    [Fact]
    public async Task UpstreamNxDomain_IsPassedOnAndCached()
    {
        const string name = "missing.example";

        DnsDatagram first = await _harness.QueryAsync(name);
        DnsDatagram second = await _harness.QueryAsync(name);

        Assert.Equal(DnsResponseCode.NxDomain, first.RCODE);
        Assert.Equal(DnsResponseCode.NxDomain, second.RCODE);
        Assert.Empty(second.Answer);
        Assert.Equal(1, Upstream.QueriesFor(name));
    }

    [Fact]
    public async Task UpstreamNoData_IsAnEmptyNoErrorAnswer()
    {
        const string name = "v4-only.example";
        Upstream.SetAddress(name, "198.51.100.3");

        DnsDatagram response = await _harness.QueryAsync(name, DnsResourceRecordType.AAAA);

        Assert.Equal(DnsResponseCode.NoError, response.RCODE);
        Assert.Empty(response.Answer);
        Assert.Equal(1, Upstream.QueriesFor(name, DnsResourceRecordType.AAAA));
    }

    internal static IPAddress AddressOf(DnsResourceRecord record) => record.RDATA switch
    {
        DnsARecordData a => a.Address,
        DnsAAAARecordData aaaa => aaaa.Address,
        _ => throw new InvalidOperationException("Not an address record: " + record.Type),
    };

    public sealed class Running : IAsyncLifetime
    {
        private LoopbackServer? _harness;

        internal LoopbackServer Harness => _harness ?? throw new InvalidOperationException("Not initialized.");

        public async ValueTask InitializeAsync()
        {
            _harness = await LoopbackServer.StartAsync();

            _harness.AddZone(Zone, "host." + Zone, "192.168.1.10");
        }

        public async ValueTask DisposeAsync()
        {
            if (_harness is not null)
                await _harness.DisposeAsync();
        }
    }
}
