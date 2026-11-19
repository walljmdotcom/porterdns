using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using DnsServerCore.Dns;
using DnsServerCore.Tests.Fixtures;
using TechnitiumLibrary.Net;
using TechnitiumLibrary.Net.Dns;
using TechnitiumLibrary.Net.Dns.ClientConnection;
using TechnitiumLibrary.Net.Proxy;
using Xunit;

namespace DnsServerCore.Tests.Config;

/// <summary>
/// Each config file upstream 15.6.2 wrote loads, and saving it again writes the same bytes. Equal
/// bytes mean every value was read into the field the writer reads it back from. The spot checks
/// catch a value that was read into the wrong field and written back from that same wrong field.
/// </summary>
[Collection(nameof(ProcessWideStateCollection))]
public sealed class ServerConfigCompatibilityTests
{
    // Where the update check and app auto-update flags sit in the dns.config fixture: after the
    // server domain, local end points, source addresses, record TTLs, responsible person, SOA
    // settings, and the zone transfer and notify network lists.
    private const int RemovedUpdateFlagsOffset = 141;

    private const int LastUpdatedOnLength = sizeof(long);

    [Fact]
    public async Task DnsConfig_SavesTheBytesItLoaded()
    {
        // Loading dns.config sets these for the whole process.
        IReadOnlyList<NetworkAddress> ipv4SourceAddresses = DnsClientConnection.IPv4SourceAddresses;
        IReadOnlyList<NetworkAddress> ipv6SourceAddresses = DnsClientConnection.IPv6SourceAddresses;
        ushort[] socketPoolExcludedPorts = UdpClientConnection.SocketPoolExcludedPorts;

        try
        {
            await AssertDnsConfigRoundTripsAsync();
        }
        finally
        {
            DnsClientConnection.IPv4SourceAddresses = ipv4SourceAddresses;
            DnsClientConnection.IPv6SourceAddresses = ipv6SourceAddresses;
            UdpClientConnection.SocketPoolExcludedPorts = socketPoolExcludedPorts;
        }
    }

    private static async Task AssertDnsConfigRoundTripsAsync()
    {
        using ConfigFolder folder = new();
        await using LogManager log = new(false, folder.Path);
        await using DnsServer server = NewServer(folder, log);

        using (FileStream fixture = Fixture.Open("dns.config"))
            server.LoadConfig(fixture);

        // The fork removed the server update check and app auto-update, and writes false into their
        // two places in the file where upstream wrote its default of true.
        byte[] expected = Fixture.Bytes("dns.config");
        Assert.Equal([1, 1], expected[RemovedUpdateFlagsOffset..(RemovedUpdateFlagsOffset + 2)]);
        expected[RemovedUpdateFlagsOffset] = 0;
        expected[RemovedUpdateFlagsOffset + 1] = 0;

        Assert.Equal(expected, File.ReadAllBytes(folder.PathOf("dns.config")));

        Assert.Equal("fixture-server.home", server.ServerDomain);
        Assert.Equal(DnsServerRecursion.UseSpecifiedNetworkACL, server.Recursion);
        Assert.Equal(DnsServerBlockingType.CustomAddress, server.BlockingType);
        Assert.Equal(["notify-key", "transfer-key"], server.TsigKeys.Keys.Order());
        Assert.Equal(
            ["192.168.50.6", "192.168.50.7:5353"],
            server.Forwarders.Select(static forwarder => forwarder.OriginalAddress)
        );
        Assert.All(server.Forwarders, static forwarder => Assert.Equal(DnsTransportProtocol.Tcp, forwarder.Protocol));
        NetProxy? proxy = server.Proxy;
        Assert.NotNull(proxy);
        Assert.Equal(NetProxyType.Socks5, proxy.Type);
        Assert.Equal(8, server.MaxConcurrentResolutionsPerCore);
    }

    [Fact]
    public async Task LogConfig_SavesTheBytesItLoaded()
    {
        using ConfigFolder folder = new();
        await using LogManager log = new(false, folder.Path);

        using (FileStream fixture = Fixture.Open("log.config"))
            log.LoadConfig(fixture);

        Assert.Equal(Fixture.Bytes("log.config"), File.ReadAllBytes(folder.PathOf("log.config")));
        Assert.Equal("fixture-logs", log.LogFolder);
        Assert.Equal(30, log.MaxLogFileDays);
        Assert.True(log.UseLocalTime);
    }

    [Fact]
    public async Task AllowedConfig_SavesTheBytesItLoaded()
    {
        using ConfigFolder folder = new();
        await using LogManager log = new(false, folder.Path);
        await using DnsServer server = NewServer(folder, log);

        using (FileStream fixture = Fixture.Open("allowed.config"))
            server.AllowedZoneManager.LoadAllowedZone(fixture);

        Assert.Equal(Fixture.Bytes("allowed.config"), File.ReadAllBytes(folder.PathOf("allowed.config")));
        Assert.Equal(2, server.AllowedZoneManager.TotalZonesAllowed);
    }

    [Fact]
    public async Task BlockedConfig_SavesTheBytesItLoaded()
    {
        using ConfigFolder folder = new();
        await using LogManager log = new(false, folder.Path);
        await using DnsServer server = NewServer(folder, log);

        using (FileStream fixture = Fixture.Open("blocked.config"))
            server.BlockedZoneManager.LoadBlockedZone(fixture);

        Assert.Equal(Fixture.Bytes("blocked.config"), File.ReadAllBytes(folder.PathOf("blocked.config")));
        Assert.Equal(2, server.BlockedZoneManager.TotalZonesBlocked);
    }

    [Fact]
    public async Task BlockListConfig_SavesTheBytesItLoaded()
    {
        using ConfigFolder folder = new();
        await using LogManager log = new(false, folder.Path);
        await using DnsServer server = NewServer(folder, log);

        using (FileStream fixture = Fixture.Open("blocklist.config"))
            server.BlockListZoneManager.LoadConfig(fixture);

        // The file ends with the last-updated time. Loading new list URLs starts an update, which
        // can rewrite that time before the file is saved, so it is left out of the comparison.
        byte[] expected = Fixture.Bytes("blocklist.config");
        byte[] saved = File.ReadAllBytes(folder.PathOf("blocklist.config"));
        Assert.Equal(expected.Length, saved.Length);
        Assert.Equal(expected[..^LastUpdatedOnLength], saved[..^LastUpdatedOnLength]);
        Assert.Equal(["http://192.0.2.1/hosts.txt", "http://192.0.2.1/plain.txt"], server.BlockListZoneManager.BlockListUrls);
        Assert.Equal(48, server.BlockListZoneManager.BlockListUpdateIntervalHours);
    }

    internal static DnsServer NewServer(ConfigFolder folder, LogManager log)
    {
        string dohwww = Path.Combine(folder.Path, "dohwww");
        Directory.CreateDirectory(dohwww);

        IReadOnlyList<IPEndPoint> localEndPoints = [new IPEndPoint(IPAddress.Loopback, 0)];
        return new DnsServer(folder.Path, dohwww, localEndPoints, log, "fixture-test");
    }
}
