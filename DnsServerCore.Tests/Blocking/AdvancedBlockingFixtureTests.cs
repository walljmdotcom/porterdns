using System;
using System.Net;
using System.Threading.Tasks;
using DnsServerCore.Tests.Fixtures;
using TechnitiumLibrary.Net.Dns;
using TechnitiumLibrary.Net.Dns.ResourceRecords;
using Xunit;

namespace DnsServerCore.Tests.Blocking;

/// <summary>
/// The Advanced Blocking config upstream 15.6.2 wrote, loaded into the app. Its list URLs point at
/// 192.0.2.1, which nothing answers, so each list is placed where the app keeps its last download.
/// </summary>
public sealed class AdvancedBlockingFixtureTests : IClassFixture<AdvancedBlockingFixtureTests.LoadedApp>
{
    private const string HomeClient = "192.168.50.21";
    private const string KidsClient = "192.168.50.20";

    private readonly LoadedApp _loaded;

    public AdvancedBlockingFixtureTests(LoadedApp loaded)
    {
        _loaded = loaded;
    }

    private AdvancedBlockingHarness App => _loaded.Harness;

    [Theory]
    [InlineData(HomeClient, "home")]
    [InlineData("192.168.50.1", "home")]
    [InlineData("10.9.8.7", "home")]
    [InlineData("2001:db8::1", "home")]
    [InlineData(KidsClient, "kids")]
    public async Task ClientAddress_PicksTheMostSpecificNetwork(string client, string group)
    {
        // Each group blocks a domain the other doesn't.
        Assert.Equal(group == "home", await App.IsBlockedAsync("blocked.fixture.test", client));
        Assert.Equal(group == "kids", await App.IsBlockedAsync("games.fixture.test", client));
    }

    public static TheoryData<string, string, string> LocalEndPointRows() => new()
    {
        // An IP end point with no port matches any port.
        { "udp 127.0.0.1:53", KidsClient, "bypass" },
        { "udp 127.0.0.1:5300", KidsClient, "bypass" },
        { "udp 192.168.50.2:53", KidsClient, "bypass" },
        { "udp 192.168.50.2:5353", KidsClient, "kids" },
        { "udp 192.168.50.3:53", HomeClient, "home" },
        { "tls kids.dot.fixture.test 192.168.50.3:853", HomeClient, "kids" },

        // A domain end point is checked before the IP end point of the same request.
        { "tls kids.dot.fixture.test 127.0.0.1:853", HomeClient, "kids" },
        { "tls other.dot.fixture.test 192.168.50.3:853", HomeClient, "home" },
        { "https https://kids.dot.fixture.test/dns-query", HomeClient, "kids" },
        { "https https://other.fixture.test/dns-query", KidsClient, "kids" },
    };

    [Theory]
    [MemberData(nameof(LocalEndPointRows))]
    public async Task LocalEndPoint_PicksItsGroupBeforeTheClientAddress(string arrivedOn, string client, string group)
    {
        IPEndPoint remote = new(IPAddress.Parse(client), 50000);

        DnsDatagram? home = await App.App.ProcessRequestAsync(Arrived(arrivedOn, "blocked.fixture.test"), remote);
        DnsDatagram? kids = await App.App.ProcessRequestAsync(Arrived(arrivedOn, "games.fixture.test"), remote);

        Assert.Equal((group == "home", group == "kids"), (home is not null, kids is not null));
    }

    [Theory]
    [InlineData("blocked.fixture.test", "fixture.test")]
    [InlineData("sub.tracker.fixture.test", "fixture.test")]
    [InlineData("hosts-blocked.fixture.test", "fixture.test")]
    [InlineData("ads.example.test", "example.test")]
    [InlineData("x.doubleclick.net", "doubleclick.net")]
    [InlineData("regex-blocked.example.test", "example.test")]
    [InlineData("adblock-blocked.fixture.test", "fixture.test")]
    public async Task HomeGroup_BlocksAsNxDomain(string domain, string soaName)
    {
        DnsDatagram? response = await App.BlockAsync(domain, HomeClient);

        Assert.NotNull(response);
        Assert.Equal(DnsResponseCode.NxDomain, response.RCODE);
        Assert.Empty(response.Answer);
        DnsResourceRecord soa = Assert.Single(response.Authority);
        Assert.Equal(DnsResourceRecordType.SOA, soa.Type);
        Assert.Equal(soaName, soa.Name);
        Assert.Equal(45u, soa.TTL);
    }

    [Theory]
    [InlineData("allowed.fixture.test")]
    [InlineData("sub.allowed.fixture.test")]
    [InlineData("allowed-by-list.fixture.test")]
    [InlineData("good.example.test")]
    [InlineData("regex-allowed.example.test")]
    [InlineData("adblock-allowed.fixture.test")]
    public async Task HomeGroup_AllowsWithoutBlocking(string domain)
    {
        Assert.True(await App.IsAllowedAsync(domain, HomeClient));
        Assert.False(await App.IsBlockedAsync(domain, HomeClient));
    }

    [Theory]
    [InlineData("notblocked.fixture.test")]
    [InlineData("fixture.test")]
    [InlineData("doubleclick.network")]
    public async Task HomeGroup_LeavesOtherDomainsAlone(string domain)
    {
        Assert.False(await App.IsAllowedAsync(domain, HomeClient));
        Assert.False(await App.IsBlockedAsync(domain, HomeClient));
    }

    // The list entry overrides the group's NXDOMAIN and IPv4 address, and falls back to the
    // group's IPv6 address since it names none.
    [Theory]
    [InlineData(DnsResourceRecordType.A, "192.168.50.250")]
    [InlineData(DnsResourceRecordType.AAAA, "::")]
    public async Task HomeGroup_CustomListEntry_AnswersItsOwnAddresses(DnsResourceRecordType type, string address)
    {
        DnsDatagram? response = await App.BlockAsync("custom-blocked.fixture.test", HomeClient, type);

        Assert.NotNull(response);
        Assert.Equal(DnsResponseCode.NoError, response.RCODE);
        DnsResourceRecord answer = Assert.Single(response.Answer);
        Assert.Equal(IPAddress.Parse(address), AddressOf(answer));
        Assert.Equal(45u, answer.TTL);
    }

    [Fact]
    public async Task HomeGroup_TxtQuery_GetsNoReport()
    {
        DnsDatagram? response = await App.BlockAsync("blocked.fixture.test", HomeClient, DnsResourceRecordType.TXT);

        Assert.NotNull(response);
        Assert.Equal(DnsResponseCode.NxDomain, response.RCODE);
    }

    [Theory]
    [InlineData("games.fixture.test")]
    [InlineData("sub.games.fixture.test")]
    [InlineData("social.fixture.test")]
    public async Task KidsGroup_AnswersTheBlockingAddress(string domain)
    {
        DnsDatagram? response = await App.BlockAsync(domain, KidsClient);

        Assert.NotNull(response);
        Assert.Equal(DnsResponseCode.NoError, response.RCODE);
        DnsResourceRecord answer = Assert.Single(response.Answer);
        Assert.Equal(domain, answer.Name);
        Assert.Equal(IPAddress.Parse("192.168.50.250"), AddressOf(answer));
    }

    [Fact]
    public async Task KidsGroup_WithNoIpv6BlockingAddress_AnswersAaaaWithNothing()
    {
        DnsDatagram? response = await App.BlockAsync("games.fixture.test", KidsClient, DnsResourceRecordType.AAAA);

        Assert.NotNull(response);
        Assert.Equal(DnsResponseCode.NoError, response.RCODE);
        Assert.Empty(response.Answer);
        Assert.Empty(response.Authority);
    }

    [Fact]
    public async Task KidsGroup_TxtQuery_GetsTheBlockingReport()
    {
        DnsDatagram? inline = await App.BlockAsync("games.fixture.test", KidsClient, DnsResourceRecordType.TXT);
        DnsDatagram? listed = await App.BlockAsync("social.fixture.test", KidsClient, DnsResourceRecordType.TXT);

        Assert.NotNull(inline);
        Assert.Equal(
            "source=advanced-blocking-app; group=kids; domain=games.fixture.test",
            ((DnsTXTRecordData)Assert.Single(inline.Answer).RDATA).GetText()
        );
        Assert.NotNull(listed);
        Assert.Equal(
            "source=advanced-blocking-app; group=kids; blockListUrl=http://192.0.2.1/social.txt; domain=social.fixture.test",
            ((DnsTXTRecordData)Assert.Single(listed.Answer).RDATA).GetText()
        );
    }

    [Theory]
    [InlineData("blocked.fixture.test")]
    [InlineData("games.fixture.test")]
    [InlineData("allowed.fixture.test")]
    public async Task BypassGroup_DecidesNothing(string domain)
    {
        IPEndPoint remote = new(IPAddress.Parse(KidsClient), 50000);
        DnsDatagram request = Arrived("udp 127.0.0.1:53", domain);

        Assert.False(await App.App.IsAllowedAsync(request, remote));
        Assert.Null(await App.App.ProcessRequestAsync(request, remote));
    }

    private static DnsDatagram Arrived(string arrivedOn, string domain)
    {
        string[] parts = arrivedOn.Split(' ');
        NameServerAddress localEndPoint = parts switch
        {
            ["udp", string ep] => new NameServerAddress(IPEndPoint.Parse(ep)),
            ["tls", string name, string ep] => new NameServerAddress(name, IPEndPoint.Parse(ep), DnsTransportProtocol.Tls),
            ["https", string url] => new NameServerAddress(new Uri(url), IPAddress.Parse("192.168.50.3")),
            _ => throw new ArgumentException("Unknown end point: " + arrivedOn, nameof(arrivedOn)),
        };

        return DnsRequest.ArrivedOn(localEndPoint, domain);
    }

    private static IPAddress AddressOf(DnsResourceRecord record) => record.RDATA switch
    {
        DnsARecordData a => a.Address,
        DnsAAAARecordData aaaa => aaaa.Address,
        _ => throw new InvalidOperationException("Not an address record: " + record.Type),
    };

    public sealed class LoadedApp : IAsyncLifetime
    {
        internal AdvancedBlockingHarness Harness { get; } = new();

        public async ValueTask InitializeAsync()
        {
            Harness.SeedDownloadedList("http://192.0.2.1/allow.txt", ["allowed-by-list.fixture.test"]);
            Harness.SeedDownloadedList("http://192.0.2.1/hosts.txt", ["0.0.0.0 hosts-blocked.fixture.test"]);
            Harness.SeedDownloadedList("http://192.0.2.1/custom.txt", ["custom-blocked.fixture.test"]);
            Harness.SeedDownloadedList("http://192.0.2.1/regex-allow.txt", ["^regex-allowed\\."]);
            Harness.SeedDownloadedList("http://192.0.2.1/regex-block.txt", ["^regex-blocked\\."]);
            Harness.SeedDownloadedList(
                "http://192.0.2.1/adblock.txt",
                ["||adblock-blocked.fixture.test^", "@@||adblock-allowed.fixture.test^"]
            );
            Harness.SeedDownloadedList("http://192.0.2.1/social.txt", ["social.fixture.test"]);

            await Harness.InitializeAsync(
                await System.IO.File.ReadAllTextAsync(
                    Fixture.PathOf("apps/advanced-blocking.config"),
                    TestContext.Current.CancellationToken
                )
            );

            await DnsRequest.WaitUntilAsync(
                async () => await Harness.IsAllowedAsync("allowed-by-list.fixture.test", HomeClient)
                    && await Harness.IsBlockedAsync("hosts-blocked.fixture.test", HomeClient)
                    && await Harness.IsBlockedAsync("custom-blocked.fixture.test", HomeClient)
                    && await Harness.IsAllowedAsync("regex-allowed.example.test", HomeClient)
                    && await Harness.IsBlockedAsync("regex-blocked.example.test", HomeClient)
                    && await Harness.IsBlockedAsync("adblock-blocked.fixture.test", HomeClient)
                    && await Harness.IsAllowedAsync("adblock-allowed.fixture.test", HomeClient)
                    && await Harness.IsBlockedAsync("social.fixture.test", KidsClient),
                "the fixture's lists to load"
            );
        }

        public ValueTask DisposeAsync() => Harness.DisposeAsync();
    }
}
