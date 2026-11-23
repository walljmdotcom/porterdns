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
/// Each blocking config file upstream 15.6.2 wrote loads, and saving it again writes the same bytes. Equal bytes mean
/// every value was read into the field the writer reads it back from. The spot checks catch a value that was read
/// into the wrong field and written back from that same wrong field. dns.config, webservice.config, and log.config
/// are import-only; <see cref="SettingsImportTests"/> checks them.
/// </summary>
public sealed class ServerConfigCompatibilityTests
{
    private const int LastUpdatedOnLength = sizeof(long);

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
