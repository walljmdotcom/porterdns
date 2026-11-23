using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using DnsServerCore.Dhcp;
using DnsServerCore.Dns;
using DnsServerCore.Dns.Zones;
using DnsServerCore.Tests.Auth;
using DnsServerCore.Tests.Dhcp;
using DnsServerCore.Tests.Fixtures;
using DnsServerCore.Tests.Zones;
using Xunit;

namespace DnsServerCore.Tests.Config;

/// <summary>
/// Upstream 15.6.2's zone files and DHCP scope files import into porter.db once, with nothing lost.
/// </summary>
public sealed class ZoneAndScopeConfigCompatibilityTests
{
    public static TheoryData<string, AuthZoneType> Zones => new()
    {
        { "fixture.test", AuthZoneType.Primary },
        { "signed.fixture.test", AuthZoneType.Primary },
        { "50.168.192.in-addr.arpa", AuthZoneType.Primary },
        { "forward.fixture.test", AuthZoneType.Forwarder },
        { "secondary.fixture.test", AuthZoneType.Secondary },
        { "stub.fixture.test", AuthZoneType.Stub },
    };

    /// <summary>
    /// The zone porter.db gives a later start holds everything reading the file gives: options, access lists, keys,
    /// history, and every record with its data and metadata. It also writes the fixture's bytes back as a zone file,
    /// in any order, since a zone's records are held in hash-ordered tables.
    /// </summary>
    [Theory]
    [MemberData(nameof(Zones))]
    public async Task ZoneFile_ImportsWithNothingLost(string zoneName, AuthZoneType type)
    {
        using ConfigFolder folder = new();
        CopyFixture(folder, zoneName, "zones");
        await using LogManager log = new(false, folder.Path);

        List<string> fromFile;
        await using (DnsServer direct = ServerConfigCompatibilityTests.NewServer(folder, log))
        {
            using FileStream fixture = Fixture.Open("zones/" + zoneName + ".zone");
            direct.AuthZoneManager.LoadZoneFrom(fixture, DateTime.UtcNow);
            fromFile = ZoneStore.Describe(direct.AuthZoneManager, zoneName);
        }

        await using (DnsServer importing = ServerConfigCompatibilityTests.NewServer(folder, log))
            await ZoneStore.OpenAsync(importing, folder.Path);

        await using DnsServer server = ServerConfigCompatibilityTests.NewServer(folder, log);
        await ZoneStore.OpenAsync(server, folder.Path);

        AuthZoneInfo? zone = server.AuthZoneManager.GetAuthZoneInfo(zoneName);
        Assert.NotNull(zone);
        Assert.Equal(type, zone.Type);
        Assert.Equal(fromFile, ZoneStore.Describe(server.AuthZoneManager, zoneName));

        using MemoryStream saved = new();
        server.AuthZoneManager.WriteZoneTo(zoneName, saved);
        ByteAssert.SameBytesInAnyOrder(Fixture.Bytes("zones/" + zoneName + ".zone"), saved.ToArray());
    }

    /// <summary>porter.db's key rows hold the key material the zone file held, as the file held it.</summary>
    [Fact]
    public async Task TheSignedZone_KeepsItsPrivateKeys()
    {
        using ConfigFolder folder = new();
        CopyFixture(folder, "signed.fixture.test", "zones");
        await using LogManager log = new(false, folder.Path);

        List<string> fromFile;
        await using (DnsServer direct = ServerConfigCompatibilityTests.NewServer(folder, log))
        {
            using FileStream fixture = Fixture.Open("zones/signed.fixture.test.zone");
            AuthZoneInfo zone = direct.AuthZoneManager.LoadZoneFrom(fixture, DateTime.UtcNow);
            fromFile =
            [
                .. (zone.DnssecPrivateKeys ?? []).Select(static key => (long)key.Algorithm + " "
                    + Convert.ToHexString(key.ExportPrivateKey())).Order(StringComparer.Ordinal),
            ];
        }

        await using (DnsServer importing = ServerConfigCompatibilityTests.NewServer(folder, log))
            await ZoneStore.OpenAsync(importing, folder.Path);

        List<string> stored =
        [
            .. (await AuthStore.RowsAsync(
                    folder.Path,
                    "SELECT k.algorithm, k.private_key FROM zone_dnssec_keys k JOIN zones z ON z.id = k.zone_id "
                    + "WHERE z.name = 'signed.fixture.test'"
                ))
                .Select(static row => row[0] + " " + (row[1] is byte[] key ? Convert.ToHexString(key) : "none"))
                .Order(StringComparer.Ordinal),
        ];

        // A KSK and a ZSK, both ECDSA P-256 (algorithm 13).
        Assert.Equal(2, stored.Count);
        Assert.All(stored, static key => Assert.StartsWith("13 ", key, StringComparison.Ordinal));
        Assert.Equal(fromFile, stored);
    }

    /// <summary>
    /// Every zone file upstream would load imports in one start: those in the zones folder and one an older release
    /// left in the config folder. Upstream's retired built-in zone files are skipped, and every file is left as it was.
    /// </summary>
    [Fact]
    public async Task EveryZoneFile_ImportsInOneStart_AndIsLeftAsItWas()
    {
        using ConfigFolder folder = new();
        string[] names =
        [
            "50.168.192.in-addr.arpa", "fixture.test", "forward.fixture.test", "secondary.fixture.test",
            "signed.fixture.test", "stub.fixture.test",
        ];
        foreach (string name in names)
            CopyFixture(folder, name, name == "forward.fixture.test" ? "" : "zones");

        string retired = folder.PathOf("zones/localhost.zone");
        await File.WriteAllBytesAsync(retired, "not a zone"u8.ToArray(), TestContext.Current.CancellationToken);
        List<string> before = Snapshot(folder);

        await using LogManager log = new(false, folder.Path);
        await using DnsServer server = ServerConfigCompatibilityTests.NewServer(folder, log);
        await ZoneStore.OpenAsync(server, folder.Path);

        Assert.Equal(names, server.AuthZoneManager.GetAllZones().Select(static z => z.Name));
        Assert.Equal(names, await ZoneStore.NamesAsync(folder.Path));
        Assert.Single(await AuthStore.RowsAsync(folder.Path, "SELECT imported_at FROM zone_import"));
        Assert.Equal(before, Snapshot(folder));
    }

    /// <summary>
    /// After the import, porter.db holds the zones: a deleted zone stays deleted, and a zone file added later is never
    /// read, even with no zone left.
    /// </summary>
    [Fact]
    public async Task TheImport_RunsOnce()
    {
        using ConfigFolder folder = new();
        CopyFixture(folder, "fixture.test", "zones");
        await using LogManager log = new(false, folder.Path);

        await using (DnsServer first = ServerConfigCompatibilityTests.NewServer(folder, log))
        {
            await ZoneStore.OpenAsync(first, folder.Path);
            Assert.True(first.AuthZoneManager.DeleteZone("fixture.test"));
            await first.AuthZoneManager.SaveZoneAsync("fixture.test");
        }

        CopyFixture(folder, "stub.fixture.test", "zones");
        List<string> before = Snapshot(folder);

        await using DnsServer second = ServerConfigCompatibilityTests.NewServer(folder, log);
        await ZoneStore.OpenAsync(second, folder.Path);

        Assert.Empty(second.AuthZoneManager.GetAllZones());
        Assert.Empty(await ZoneStore.NamesAsync(folder.Path));
        Assert.Equal(before, Snapshot(folder));
    }

    [Fact]
    public async Task NoZoneFiles_StartsWithNoZones_AndNeverImportsLater()
    {
        using ConfigFolder folder = new();
        await using LogManager log = new(false, folder.Path);

        await using (DnsServer first = ServerConfigCompatibilityTests.NewServer(folder, log))
            await ZoneStore.OpenAsync(first, folder.Path);

        Assert.Single(await AuthStore.RowsAsync(folder.Path, "SELECT imported_at FROM zone_import"));
        CopyFixture(folder, "fixture.test", "zones");

        await using DnsServer second = ServerConfigCompatibilityTests.NewServer(folder, log);
        await ZoneStore.OpenAsync(second, folder.Path);
        Assert.Empty(second.AuthZoneManager.GetAllZones());
    }

    public static TheoryData<string, byte[]> UnreadableZoneFiles => new()
    {
        { "empty", [] },
        { "not a zone file", "XX\u0004 nothing here"u8.ToArray() },
        { "an unknown version", [(byte)'D', (byte)'Z', 9, 0, 0, 0, 0] },
        { "cut short", Fixture.Bytes("zones/fixture.test.zone")[..200] },
    };

    /// <summary>
    /// A zone file that can't be read fails the start with its name, and nothing is imported, not even the zones that
    /// read: after the import the files are never read again, so skipping one would lose that zone for good.
    /// </summary>
    [Theory]
    [MemberData(nameof(UnreadableZoneFiles))]
    public async Task AnUnreadableZoneFile_ImportsNothing(string what, byte[] bytes)
    {
        _ = what;
        using ConfigFolder folder = new();
        CopyFixture(folder, "fixture.test", "zones");
        string bad = folder.PathOf("zones/bad.test.zone");
        await File.WriteAllBytesAsync(bad, bytes, TestContext.Current.CancellationToken);

        await using LogManager log = new(false, folder.Path);
        await using DnsServer server = ServerConfigCompatibilityTests.NewServer(folder, log);

        InvalidDataException refused =
            await Assert.ThrowsAsync<InvalidDataException>(() => ZoneStore.OpenAsync(server, folder.Path));

        Assert.Contains(bad, refused.Message, StringComparison.Ordinal);
        Assert.Contains("no zone was imported", refused.Message, StringComparison.Ordinal);
        await AssertNothingImportedAsync(folder, server);
    }

    [Fact]
    public async Task AZoneFileInBothFolders_ImportsNothing()
    {
        using ConfigFolder folder = new();
        CopyFixture(folder, "fixture.test", "zones");
        CopyFixture(folder, "fixture.test", "");

        await using LogManager log = new(false, folder.Path);
        await using DnsServer server = ServerConfigCompatibilityTests.NewServer(folder, log);

        InvalidDataException refused =
            await Assert.ThrowsAsync<InvalidDataException>(() => ZoneStore.OpenAsync(server, folder.Path));

        Assert.Contains("fixture.test.zone' in both", refused.Message, StringComparison.Ordinal);
        await AssertNothingImportedAsync(folder, server);
    }

    /// <summary>
    /// The scope porter.db gives a later start holds everything reading the file gives, and writes the fixture's
    /// bytes back as a scope file.
    /// </summary>
    [Fact]
    public async Task ScopeFile_ImportsWithNothingLost()
    {
        using ConfigFolder folder = new();
        CopyScopeFixture(folder, "Fixture.scope");
        await using LogManager log = new(false, folder.Path);

        List<string> fromFile;
        using (DhcpServer direct = ScopeStore.NewServer(folder, log))
        using (Scope read = LoadScope(log, direct))
            fromFile = ScopeStore.Describe(read);

        using (DhcpServer importing = ScopeStore.NewServer(folder, log, FixtureNetwork()))
        {
            await ScopeStore.OpenAsync(importing, folder.Path);
            await importing.StopAsync();
        }

        using DhcpServer server = ScopeStore.NewServer(folder, log, FixtureNetwork());
        await ScopeStore.OpenAsync(server, folder.Path);

        Scope scope = Assert.Single(server.Scopes.Values);
        Assert.Equal(fromFile, ScopeStore.Describe(scope));

        using MemoryStream saved = new();
        scope.WriteTo(saved);
        Assert.Equal(Fixture.Bytes("scopes/Fixture.scope"), saved.ToArray());

        Assert.Equal("Fixture", scope.Name);
        Assert.Equal(IPAddress.Parse("192.168.50.100"), scope.StartingAddress);
        Assert.Equal(IPAddress.Parse("192.168.50.199"), scope.EndingAddress);
        Assert.Equal(12, scope.LeaseTimeHours);
        Assert.Equal(30, scope.LeaseTimeMinutes);
        Assert.Equal(["fixture.test", "home"], scope.DomainSearchList);
        Lease reserved = Assert.Single(scope.ReservedLeases);
        Assert.Equal(IPAddress.Parse("192.168.50.150"), reserved.Address);
        Assert.Equal("printer", reserved.HostName);
        Assert.True(scope.BlockLocallyAdministeredMacAddresses);

        await server.StopAsync();
    }

    /// <summary>
    /// After the import, porter.db holds the scopes: a deleted scope stays deleted, and the scope file is left as it
    /// was and never read again.
    /// </summary>
    [Fact]
    public async Task TheScopeImport_RunsOnce()
    {
        using ConfigFolder folder = new();
        CopyScopeFixture(folder, "Fixture.scope");
        byte[] before = await File.ReadAllBytesAsync(
            folder.PathOf("scopes/Fixture.scope"),
            TestContext.Current.CancellationToken
        );
        await using LogManager log = new(false, folder.Path);

        using (DhcpServer first = ScopeStore.NewServer(folder, log, FixtureNetwork()))
        {
            await ScopeStore.OpenAsync(first, folder.Path);
            Assert.Equal(["Fixture"], await ScopeStore.NamesAsync(folder.Path));

            await first.DeleteScopeAsync("Fixture");
            Assert.Empty(await ScopeStore.NamesAsync(folder.Path));
            await first.StopAsync();
        }

        using DhcpServer second = ScopeStore.NewServer(folder, log, FixtureNetwork());
        await ScopeStore.OpenAsync(second, folder.Path);

        Assert.Empty(second.Scopes);
        Assert.Empty(await ScopeStore.NamesAsync(folder.Path));
        Assert.Single(await AuthStore.RowsAsync(folder.Path, "SELECT imported_at FROM dhcp_import"));
        Assert.Equal(
            before,
            await File.ReadAllBytesAsync(folder.PathOf("scopes/Fixture.scope"), TestContext.Current.CancellationToken)
        );

        await second.StopAsync();
    }

    /// <summary>
    /// A config folder with no scopes folder is a first start, which gets upstream's default scope, turned off. Once
    /// deleted it stays deleted.
    /// </summary>
    [Fact]
    public async Task NoScopesFolder_MakesTheDefaultScope_AndOnlyOnce()
    {
        using ConfigFolder folder = new();
        await using LogManager log = new(false, folder.Path);

        using (DhcpServer first = ScopeStore.NewServer(folder, log))
        {
            await ScopeStore.OpenAsync(first, folder.Path);

            Scope scope = Assert.Single(first.Scopes.Values);
            Assert.Equal("Default", scope.Name);
            Assert.False(scope.Enabled);
            Assert.Equal(["Default"], await ScopeStore.NamesAsync(folder.Path));
            Assert.False(Directory.Exists(folder.PathOf("scopes")));

            await first.DeleteScopeAsync("Default");
            await first.StopAsync();
        }

        using DhcpServer second = ScopeStore.NewServer(folder, log);
        await ScopeStore.OpenAsync(second, folder.Path);

        Assert.Empty(second.Scopes);
        await second.StopAsync();
    }

    [Fact]
    public async Task AnEmptyScopesFolder_StartsWithNoScopes()
    {
        using ConfigFolder folder = new();
        Directory.CreateDirectory(folder.PathOf("scopes"));
        await using LogManager log = new(false, folder.Path);

        using DhcpServer server = ScopeStore.NewServer(folder, log);
        await ScopeStore.OpenAsync(server, folder.Path);

        Assert.Empty(server.Scopes);
        Assert.Single(await AuthStore.RowsAsync(folder.Path, "SELECT imported_at FROM dhcp_import"));
        await server.StopAsync();
    }

    public static TheoryData<string, byte[]> UnreadableScopeFiles => new()
    {
        { "empty", [] },
        { "not a scope file", "XX\u000a nothing here"u8.ToArray() },
        { "an unknown version", [(byte)'S', (byte)'C', 99, 0, 0, 0, 0] },
        { "cut short", Fixture.Bytes("scopes/Fixture.scope")[..40] },
    };

    /// <summary>
    /// A scope file that can't be read fails the start with its name, and nothing is imported, not even the scopes
    /// that read: after the import the files are never read again, so skipping one would lose that scope for good.
    /// </summary>
    [Theory]
    [MemberData(nameof(UnreadableScopeFiles))]
    public async Task AnUnreadableScopeFile_ImportsNothing(string what, byte[] bytes)
    {
        _ = what;
        using ConfigFolder folder = new();
        CopyScopeFixture(folder, "Fixture.scope");
        string bad = folder.PathOf("scopes/Bad.scope");
        await File.WriteAllBytesAsync(bad, bytes, TestContext.Current.CancellationToken);

        await using LogManager log = new(false, folder.Path);
        using DhcpServer server = ScopeStore.NewServer(folder, log, FixtureNetwork());

        InvalidDataException refused =
            await Assert.ThrowsAsync<InvalidDataException>(() => ScopeStore.OpenAsync(server, folder.Path));

        Assert.Contains(bad, refused.Message, StringComparison.Ordinal);
        Assert.Contains("no scope was imported", refused.Message, StringComparison.Ordinal);
        await AssertNoScopeImportedAsync(folder, server);
    }

    [Fact]
    public async Task TheSameScopeInTwoFiles_ImportsNothing()
    {
        using ConfigFolder folder = new();
        CopyScopeFixture(folder, "Fixture.scope");
        CopyScopeFixture(folder, "Copy.scope");

        await using LogManager log = new(false, folder.Path);
        using DhcpServer server = ScopeStore.NewServer(folder, log, FixtureNetwork());

        InvalidDataException refused =
            await Assert.ThrowsAsync<InvalidDataException>(() => ScopeStore.OpenAsync(server, folder.Path));

        Assert.Contains("the scope 'Fixture' in both", refused.Message, StringComparison.Ordinal);
        await AssertNoScopeImportedAsync(folder, server);
    }

    private static async Task AssertNothingImportedAsync(ConfigFolder folder, DnsServer server)
    {
        Assert.Empty(server.AuthZoneManager.GetAllZones());
        Assert.Null(server.AuthZoneManager.GetAuthZoneInfo("fixture.test"));
        Assert.Empty(await ZoneStore.NamesAsync(folder.Path));
        Assert.Empty(await AuthStore.RowsAsync(folder.Path, "SELECT imported_at FROM zone_import"));
    }

    /// <param name="subfolder">The folder under the config folder, or empty for the config folder itself.</param>
    private static void CopyFixture(ConfigFolder folder, string zoneName, string subfolder)
    {
        string target = subfolder.Length == 0 ? folder.Path : folder.PathOf(subfolder);
        Directory.CreateDirectory(target);
        File.Copy(Fixture.PathOf("zones/" + zoneName + ".zone"), Path.Combine(target, zoneName + ".zone"));
    }

    /// <summary>Each zone file in the config folder and its zones folder: path and bytes in hex, sorted.</summary>
    private static List<string> Snapshot(ConfigFolder folder) =>
        [
            .. Directory.GetFiles(folder.Path, "*.zone", SearchOption.AllDirectories)
                .Select(static file => file + " " + Convert.ToHexString(File.ReadAllBytes(file)))
                .Order(StringComparer.Ordinal),
        ];

    private static async Task AssertNoScopeImportedAsync(ConfigFolder folder, DhcpServer server)
    {
        Assert.Empty(server.Scopes);
        Assert.Empty(await ScopeStore.NamesAsync(folder.Path));
        Assert.Empty(await AuthStore.RowsAsync(folder.Path, "SELECT imported_at FROM dhcp_import"));
    }

    /// <summary>Copies the scope fixture into the config folder's scopes folder under a file name.</summary>
    private static void CopyScopeFixture(ConfigFolder folder, string fileName)
    {
        Directory.CreateDirectory(folder.PathOf("scopes"));
        File.Copy(Fixture.PathOf("scopes/Fixture.scope"), folder.PathOf("scopes/" + fileName));
    }

    /// <summary>A network with a static address in the fixture scope's subnet, so the scope turns on at once.</summary>
    private static FakeDhcpNetwork FixtureNetwork()
    {
        FakeDhcpNetwork network = new();
        network.SetInterfaces(FakeDhcpNetwork.Static("192.168.50.1", DhcpHarness.InterfaceIndex));
        return network;
    }

    private static Scope LoadScope(LogManager log, DhcpServer dhcpServer)
    {
        using FileStream fixture = Fixture.Open("scopes/Fixture.scope");
        return new Scope(fixture, log, dhcpServer);
    }
}
