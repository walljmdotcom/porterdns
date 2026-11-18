using System.Threading.Tasks;
using DnsServerCore.Dns;
using DnsServerCore.Tests.Config;
using TechnitiumLibrary.Net.Dns;
using TechnitiumLibrary.Net.Dns.ResourceRecords;
using Xunit;

namespace DnsServerCore.Tests.Blocking;

/// <summary>
/// The server's own blocked and allowed domains, entered one at a time rather than from a list.
/// </summary>
public sealed class BlockedAndAllowedZoneManagerTests
{
    [Theory]
    [InlineData("blocked.test", true)]
    [InlineData("sub.blocked.test", true)]
    [InlineData("a.b.c.blocked.test", true)]
    [InlineData("SUB.Blocked.TEST", true)]
    [InlineData("xblocked.test", false)]
    [InlineData("test", false)]
    [InlineData("blocked.test.other", false)]
    [InlineData("other.test", false)]
    public async Task BlockedDomain_AlsoBlocksItsSubdomains(string domain, bool blocked)
    {
        using ConfigFolder folder = new();
        await using LogManager log = new(false, folder.Path);
        await using DnsServer server = ServerConfigCompatibilityTests.NewServer(folder, log);

        Assert.True(server.BlockedZoneManager.BlockZone("blocked.test"));

        DnsDatagram? response = server.BlockedZoneManager.Query(DnsRequest.For(domain));

        Assert.Equal(blocked, response is not null);
        if (response is not null)
        {
            // The server reads the blocked domain from this SOA when it builds the blocking answer.
            DnsResourceRecord soa = Assert.Single(response.Authority);
            Assert.Equal(DnsResourceRecordType.SOA, soa.Type);
            Assert.Equal("blocked.test", soa.Name);
        }
    }

    [Fact]
    public async Task NoBlockedDomains_QueryReturnsNull()
    {
        using ConfigFolder folder = new();
        await using LogManager log = new(false, folder.Path);
        await using DnsServer server = ServerConfigCompatibilityTests.NewServer(folder, log);

        Assert.Null(server.BlockedZoneManager.Query(DnsRequest.For("anything.test")));
    }

    [Fact]
    public async Task DeletedBlockedDomain_NoLongerBlocks()
    {
        using ConfigFolder folder = new();
        await using LogManager log = new(false, folder.Path);
        await using DnsServer server = ServerConfigCompatibilityTests.NewServer(folder, log);

        server.BlockedZoneManager.ImportZones(["one.test", "two.test"]);
        Assert.True(server.BlockedZoneManager.DeleteZone("one.test"));

        Assert.Null(server.BlockedZoneManager.Query(DnsRequest.For("sub.one.test")));
        Assert.NotNull(server.BlockedZoneManager.Query(DnsRequest.For("sub.two.test")));
    }

    [Fact]
    public async Task NearestBlockedParent_NamesTheBlockedDomain()
    {
        using ConfigFolder folder = new();
        await using LogManager log = new(false, folder.Path);
        await using DnsServer server = ServerConfigCompatibilityTests.NewServer(folder, log);

        server.BlockedZoneManager.ImportZones(["blocked.test", "inner.blocked.test"]);

        DnsDatagram? response = server.BlockedZoneManager.Query(DnsRequest.For("a.inner.blocked.test"));

        Assert.NotNull(response);
        Assert.Equal("inner.blocked.test", Assert.Single(response.Authority).Name);
    }

    [Theory]
    [InlineData("wild.test", false)]
    [InlineData("a.wild.test", true)]
    [InlineData("a.b.wild.test", true)]
    [InlineData("*.wild.test", true)]
    [InlineData("other.test", false)]
    public async Task WildcardBlockedDomain_BlocksSubdomainsButNotTheParent(string domain, bool blocked)
    {
        using ConfigFolder folder = new();
        await using LogManager log = new(false, folder.Path);
        await using DnsServer server = ServerConfigCompatibilityTests.NewServer(folder, log);

        server.BlockedZoneManager.BlockZone("*.wild.test");

        Assert.Equal(blocked, server.BlockedZoneManager.Query(DnsRequest.For(domain)) is not null);
    }

    [Theory]
    [InlineData("allowed.test", true)]
    [InlineData("sub.allowed.test", true)]
    [InlineData("a.b.c.allowed.test", true)]
    [InlineData("SUB.Allowed.TEST", true)]
    [InlineData("xallowed.test", false)]
    [InlineData("test", false)]
    [InlineData("other.test", false)]
    public async Task AllowedDomain_AlsoAllowsItsSubdomains(string domain, bool allowed)
    {
        using ConfigFolder folder = new();
        await using LogManager log = new(false, folder.Path);
        await using DnsServer server = ServerConfigCompatibilityTests.NewServer(folder, log);

        Assert.True(server.AllowedZoneManager.AllowZone("allowed.test"));

        Assert.Equal(allowed, server.AllowedZoneManager.IsAllowed(DnsRequest.For(domain)));
    }

    [Theory]
    [InlineData(DnsResourceRecordType.A)]
    [InlineData(DnsResourceRecordType.AAAA)]
    [InlineData(DnsResourceRecordType.TXT)]
    [InlineData(DnsResourceRecordType.MX)]
    public async Task AllowedDomain_AllowsEveryQueryType(DnsResourceRecordType type)
    {
        using ConfigFolder folder = new();
        await using LogManager log = new(false, folder.Path);
        await using DnsServer server = ServerConfigCompatibilityTests.NewServer(folder, log);

        server.AllowedZoneManager.AllowZone("allowed.test");

        Assert.True(server.AllowedZoneManager.IsAllowed(DnsRequest.For("sub.allowed.test", type)));
    }
}
