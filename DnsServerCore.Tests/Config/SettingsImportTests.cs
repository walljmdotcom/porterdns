using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Numerics;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using DnsServerCore.Api;
using DnsServerCore.Dns;
using DnsServerCore.Settings;
using DnsServerCore.Tests.Auth;
using DnsServerCore.Tests.Fixtures;
using JMW.Migrations.Sqlite;
using TechnitiumLibrary.Net;
using TechnitiumLibrary.Net.Dns;
using TechnitiumLibrary.Net.Dns.ClientConnection;
using TechnitiumLibrary.Net.Proxy;
using Xunit;

namespace DnsServerCore.Tests.Config;

/// <summary>
/// The first start with no settings in porter.db imports upstream 15.6.2's dns.config, webservice.config, and
/// log.config once, with nothing lost, and every later start loads porter.db. Importing and loading set process-wide
/// statics (the outbound source addresses and the excluded UDP ports), so this runs alone and puts them back.
/// </summary>
[Collection(nameof(ProcessWideStateCollection))]
public sealed class SettingsImportTests : IDisposable
{
    // Where the update check and app auto-update flags sit in the dns.config fixture: after the server domain, local
    // end points, source addresses, record TTLs, responsible person, SOA settings, and the zone transfer and notify
    // network lists.
    private const int RemovedUpdateFlagsOffset = 141;

    private static readonly string[] SettingsFiles =
    [
        SettingsStorage.DnsConfigFileName,
        SettingsStorage.WebServiceConfigFileName,
        SettingsStorage.LogConfigFileName,
    ];

    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    private readonly IReadOnlyList<NetworkAddress> _ipv4SourceAddresses = DnsClientConnection.IPv4SourceAddresses;
    private readonly IReadOnlyList<NetworkAddress> _ipv6SourceAddresses = DnsClientConnection.IPv6SourceAddresses;
    private readonly ushort[] _socketPoolExcludedPorts = UdpClientConnection.SocketPoolExcludedPorts;

    public void Dispose()
    {
        DnsClientConnection.IPv4SourceAddresses = _ipv4SourceAddresses;
        DnsClientConnection.IPv6SourceAddresses = _ipv6SourceAddresses;
        UdpClientConnection.SocketPoolExcludedPorts = _socketPoolExcludedPorts;
    }

    /// <summary>
    /// The fixtures imported into porter.db and loaded back hold every value the fixtures read straight from the
    /// files do, field for field, and write the fixtures' own bytes back in upstream's formats.
    /// </summary>
    [Fact]
    public async Task UpstreamFiles_ImportWithNothingLost()
    {
        using ConfigFolder folder = new();
        CopyFixtures(folder);

        await (await SettingsRig.OpenAsync(folder)).DisposeAsync();
        await using SettingsRig loaded = await SettingsRig.OpenAsync(folder);

        // Captured before anything else sets the process-wide statics the DNS settings include.
        List<string> stored = SettingsRig.Describe(loaded.Capture());
        byte[] dnsConfig = Written(loaded.Server.WriteBackupTo);

        // The fork removed the server update check and app auto-update, and writes false into their two places in the
        // file where upstream wrote its default of true.
        byte[] expected = Fixture.Bytes("dns.config");
        Assert.Equal([1, 1], expected[RemovedUpdateFlagsOffset..(RemovedUpdateFlagsOffset + 2)]);
        expected[RemovedUpdateFlagsOffset] = 0;
        expected[RemovedUpdateFlagsOffset + 1] = 0;

        Assert.Equal(expected, dnsConfig);
        Assert.Equal(Fixture.Bytes("webservice.config"), Written(loaded.WebService.WriteConsoleBackupTo));
        Assert.Equal(Fixture.Bytes("log.config"), Written(loaded.Log.WriteBackupTo));

        // A first start in another folder holds what it read from the files, before any of it reached porter.db.
        using ConfigFolder otherFolder = new();
        CopyFixtures(otherFolder);
        await using (SettingsRig fromFiles = await SettingsRig.OpenAsync(otherFolder))
            Assert.Equal(SettingsRig.Describe(fromFiles.Capture()), stored);

        DnsServer server = loaded.Server;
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

        Assert.Equal("fixture-logs", loaded.Log.LogFolder);
        Assert.Equal(30, loaded.Log.MaxLogFileDays);
        Assert.True(loaded.Log.UseLocalTime);

        // The values came from porter.db's rows, not from memory left by the import.
        Assert.Equal(
            "fixture-server.home",
            Assert.Single(await AuthStore.RowsAsync(folder.Path, "SELECT server_domain FROM settings_server"))[0]
        );
        Assert.Equal(
            "fixture-logs",
            Assert.Single(await AuthStore.RowsAsync(folder.Path, "SELECT folder FROM settings_server_log"))[0]
        );
    }

    /// <summary>
    /// A later start reads porter.db, not the files: a change saved after the import stays, a file that no longer
    /// reads is ignored, and the import writes none of the files.
    /// </summary>
    [Fact]
    public async Task TheImport_RunsOnce_AndLeavesTheFilesAsTheyWere()
    {
        using ConfigFolder folder = new();
        CopyFixtures(folder);

        await using (SettingsRig imported = await SettingsRig.OpenAsync(folder))
        {
            imported.Server.ServerDomain = "changed.home";
            await imported.Storage.SaveAsync();
        }

        foreach (string file in SettingsFiles)
            Assert.Equal(Fixture.Bytes(file), await File.ReadAllBytesAsync(folder.PathOf(file), CancellationToken));

        await File.WriteAllBytesAsync(folder.PathOf("dns.config"), "XX"u8.ToArray(), CancellationToken);

        await using SettingsRig loaded = await SettingsRig.OpenAsync(folder);
        Assert.Equal("changed.home", loaded.Server.ServerDomain);
        Assert.Equal("fixture-logs", loaded.Log.LogFolder);
        Assert.Equal("XX"u8.ToArray(), await File.ReadAllBytesAsync(folder.PathOf("dns.config"), CancellationToken));
    }

    public static TheoryData<string, byte[]> UnreadableFiles =>
        new()
        {
            { "dns.config", "XX not a config"u8.ToArray() },
            { "dns.config", [(byte)'D', (byte)'C', 7, 4] },
            { "dns.config", [(byte)'D', (byte)'C', 99] },
            { "webservice.config", [(byte)'W', (byte)'C', 9] },
            { "webservice.config", [(byte)'W', (byte)'C', 4, 0x50] },
            { "log.config", [(byte)'L', (byte)'S', 3] },
            { "log.config", "LS"u8.ToArray() },
        };

    [Theory]
    [MemberData(nameof(UnreadableFiles))]
    public async Task AFileThatDoesntRead_ImportsNothing_AndFailsTheStart(string file, byte[] content)
    {
        using ConfigFolder folder = new();
        CopyFixtures(folder);
        await File.WriteAllBytesAsync(folder.PathOf(file), content, CancellationToken);

        InvalidDataException refused = await RefusedAsync(folder);

        Assert.Contains("'" + folder.PathOf(file) + "'", refused.Message, StringComparison.Ordinal);
        Assert.Empty(await AuthStore.RowsAsync(folder.Path, "SELECT id FROM settings"));
        Assert.Empty(await AuthStore.RowsAsync(folder.Path, "SELECT server_domain FROM settings_server"));
    }

    [Fact]
    public async Task ADnsConfigFromBeforeV14_ImportsNothing()
    {
        using ConfigFolder folder = new();
        await File.WriteAllBytesAsync(folder.PathOf("dns.config"), "DS\u0001"u8.ToArray(), CancellationToken);

        InvalidDataException refused = await RefusedAsync(folder);

        Assert.Contains("before Technitium DNS Server v14.0", refused.Message, StringComparison.Ordinal);
        Assert.Empty(await AuthStore.RowsAsync(folder.Path, "SELECT id FROM settings"));
    }

    /// <summary>A first start with none of the files takes the defaults and writes them to porter.db.</summary>
    [Fact]
    public async Task AFirstStartWithNoFiles_TakesTheDefaults()
    {
        using ConfigFolder folder = new();
        File.Delete(folder.PathOf("log.config"));

        // Portable, so the default log folder is under the config folder rather than /var/log.
        await using (SettingsRig first = await SettingsRig.OpenAsync(folder, portable: true))
            Assert.True(first.Storage.MadeDefaultConsoleSettings);

        await using SettingsRig loaded = await SettingsRig.OpenAsync(folder, portable: true);

        Assert.True(loaded.Log.LoggingType.HasFlag(LoggingType.File));
        Assert.Equal("logs", loaded.Log.LogFolder);
        Assert.Equal(365, loaded.Log.MaxLogFileDays);
        Assert.Equal(DnsServerRecursion.AllowOnlyForPrivateNetworks, loaded.Server.Recursion);
        Assert.True(loaded.Server.DnssecValidation);
        Assert.Equal(10000, loaded.Server.CacheZoneManager.MaximumEntries);
        Assert.Equal(365, loaded.Server.StatsManager.MaxStatFileDays);
        Assert.Equal(5380, ((IApiHost)loaded.WebService).ConsoleSettings.Settings.HttpPort);
        Assert.False(loaded.Storage.MadeDefaultConsoleSettings);

        foreach (string file in SettingsFiles)
            Assert.False(File.Exists(folder.PathOf(file)), file + " was written.");
    }

    public static TheoryData<string, string> Damage =>
        new()
        {
            { "DELETE FROM settings_cache", "it has no cache settings" },
            { "DELETE FROM settings_console", "it has no console settings" },
            { "UPDATE settings_server SET ipv6_mode = 9", "IPv6 mode 9" },
            { "UPDATE settings_recursion SET mode = 9", "recursion setting 9" },
            { "UPDATE settings_server_log SET logging_type = 9", "logging type 9" },
            { "UPDATE settings_forwarding SET proxy_type = 2, proxy_address = NULL", "a proxy is set with no address" },
            {
                "INSERT INTO settings_forwarders (position, protocol, address) VALUES (9, 99, '192.0.2.1')",
                "forwarder protocol 99"
            },
            { "UPDATE settings_tsig_keys SET algorithm = 99", "TSIG algorithm 99" },
            { "UPDATE settings_server SET responsible_person = 'not an address'", "" },
            { "UPDATE settings_recursion SET retries = 9999999999", "" },
            { "UPDATE settings_server SET udp_payload_size = -1", "" },
        };

    /// <summary>porter.db's settings, partly gone or holding values the server can't take, refuse the start.</summary>
    [Theory]
    [MemberData(nameof(Damage))]
    public async Task DamagedSettings_AreRefused_AndNothingIsWritten(string damage, string reason)
    {
        using ConfigFolder folder = new();
        CopyFixtures(folder);
        await (await SettingsRig.OpenAsync(folder)).DisposeAsync();
        await AuthStore.RowsAsync(folder.Path, damage);
        List<object?[]> before = await AuthStore.RowsAsync(folder.Path, "SELECT * FROM settings_server");

        InvalidDataException refused = await RefusedAsync(folder);

        Assert.StartsWith("porter.db's settings are damaged: ", refused.Message, StringComparison.Ordinal);
        Assert.Contains(reason, refused.Message, StringComparison.Ordinal);
        Assert.Equal(before, await AuthStore.RowsAsync(folder.Path, "SELECT * FROM settings_server"));
    }

    /// <summary>Sections left without the settings row, which needs foreign keys turned off, refuse the open.</summary>
    [Fact]
    public async Task SectionsWithoutTheSettingsRow_AreRefused()
    {
        using ConfigFolder folder = new();
        CopyFixtures(folder);
        await (await SettingsRig.OpenAsync(folder)).DisposeAsync();
        await AuthStore.RowsAsync(folder.Path, "PRAGMA foreign_keys = OFF; DELETE FROM settings");

        DatabaseMigrationException refused =
            await Assert.ThrowsAsync<DatabaseMigrationException>(() => SettingsRig.OpenAsync(folder));

        Assert.Contains("settings_server -> settings", refused.Message, StringComparison.Ordinal);
        Assert.NotEmpty(await AuthStore.RowsAsync(folder.Path, "SELECT server_domain FROM settings_server"));
    }

    /// <summary>
    /// The certificate files the settings name, and the self-signed one upstream made, are read once at the import and
    /// kept in porter.db, so a start after the files are gone loads them from there. No certificate here has a private
    /// key (AGENTS.md has why), so each load ends at the private key check, and the log shows it got that far from
    /// porter.db.
    /// </summary>
    [Fact]
    public async Task CertificateFiles_AreKeptInPorterDb_AndLoadFromThereOnceTheFilesAreGone()
    {
        using ConfigFolder folder = new();
        WriteFileLogConfig(folder);

        byte[] consoleCertificate = KeylessPkcs12("console.test", "console-password");
        byte[] dnsCertificate = KeylessPkcs12("dns.test", "dns-password");
        byte[] selfSigned = KeylessPkcs12("self-signed.test", null);
        await File.WriteAllBytesAsync(folder.PathOf("console.pfx"), consoleCertificate, CancellationToken);
        await File.WriteAllBytesAsync(folder.PathOf("dns.pfx"), dnsCertificate, CancellationToken);
        await File.WriteAllBytesAsync(folder.PathOf("self-signed-cert.pfx"), selfSigned, CancellationToken);

        WebServiceHarness.WriteWebServiceConfig(folder, 5380, "console.pfx", "console-password", selfSigned: true);
        await WriteDnsConfigNamingAsync(folder, "dns.pfx", "dns-password");

        await (await SettingsRig.OpenAsync(folder)).DisposeAsync();

        List<object?[]> rows = await AuthStore.RowsAsync(
            folder.Path,
            "SELECT name, pkcs12, source_modified_at FROM settings_certificates ORDER BY name"
        );
        Assert.Equal(["console", "console-self-signed", "dns"], rows.Select(static row => (string?)row[0]));
        Assert.Equal(consoleCertificate, rows[0][1]);
        Assert.Equal(selfSigned, rows[1][1]);
        Assert.Equal(dnsCertificate, rows[2][1]);
        Assert.Null(rows[1][2]);

        foreach (string file in (string[])["console.pfx", "dns.pfx", "self-signed-cert.pfx"])
            File.Delete(folder.PathOf(file));

        string logFolder;
        await using (SettingsRig loaded = await SettingsRig.OpenAsync(folder))
        {
            logFolder = loaded.Log.LogFolderAbsolutePath;

            Assert.Equal("dns.pfx", loaded.Server.DnsTlsCertificatePath);
            Assert.Equal("dns-password", loaded.Server.DnsTlsCertificatePassword);
            Assert.Equal(dnsCertificate, loaded.Server.StoredTlsCertificate?.Pkcs12);

            StoredConsoleSettings console = loaded.WebService.CaptureConsoleSettings();
            Assert.Equal("console.pfx", console.Console.CertificatePath);
            Assert.Equal("console-password", console.Console.CertificatePassword);
            Assert.Equal(consoleCertificate, console.Certificate?.Pkcs12);
            Assert.Equal(selfSigned, console.SelfSignedCertificate?.Pkcs12);
        }

        // Disposing the log wrote out what it held.
        string log = string.Concat(Directory.GetFiles(logFolder, "*.log").Select(File.ReadAllText));
        string[] expected =
        [
            "loading DNS Server TLS certificate: porter.db, as read from dns.pfx",
            "DNS Server TLS certificate file must contain a certificate with private key.",
            "loading Web Service TLS certificate: porter.db, as read from console.pfx",
            "Web Service TLS certificate file must contain a certificate with private key.",
        ];
        Assert.All(expected, line => Assert.Contains(line, log, StringComparison.Ordinal));
        Assert.DoesNotContain("does not exists", log, StringComparison.Ordinal);
    }

    private static Task<InvalidDataException> RefusedAsync(ConfigFolder folder) =>
        Assert.ThrowsAsync<InvalidDataException>(() => SettingsRig.OpenAsync(folder));

    private static void CopyFixtures(ConfigFolder folder)
    {
        foreach (string file in SettingsFiles)
            File.Copy(Fixture.PathOf(file), folder.PathOf(file), overwrite: true);
    }

    private static byte[] Written(Action<Stream> write)
    {
        using MemoryStream stream = new();
        write(stream);
        return stream.ToArray();
    }

    /// <summary>An upstream log.config that logs to files in the folder's logs folder.</summary>
    private static void WriteFileLogConfig(ConfigFolder folder)
    {
        using FileStream stream = File.Create(folder.PathOf("log.config"));
        using BinaryWriter writer = new(stream);
        writer.Write("LS"u8);
        writer.Write((byte)2); // version
        writer.Write((byte)LoggingType.File);
        writer.Write((byte)4);
        writer.Write(Encoding.ASCII.GetBytes("logs"));
        writer.Write(false); // no stack trace
        writer.Write(0); // max log file days
        writer.Write(false); // use local time
    }

    /// <summary>An upstream dns.config naming the file at <paramref name="path"/> as the DNS certificate.</summary>
    private static async Task WriteDnsConfigNamingAsync(ConfigFolder folder, string path, string password)
    {
        await using LogManager log = new(false, folder.Path);
        await using DnsServer server = ServerConfigCompatibilityTests.NewServer(folder, log);

        // The file has no private key, so it doesn't load, and the path is set all the same.
        server.SetDnsTlsCertificate(path, password);

        await using FileStream stream = File.Create(folder.PathOf("dns.config"));
        server.WriteBackupTo(stream);
    }

    /// <summary>A PKCS #12 file holding one certificate and no private key, signed by a key then dropped.</summary>
    private static byte[] KeylessPkcs12(string name, string? password)
    {
        using ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        X500DistinguishedName subject = new("CN=" + name);
        CertificateRequest request = new(subject, key, HashAlgorithmName.SHA256);
        DateTimeOffset now = DateTimeOffset.UtcNow;

        using X509Certificate2 certificate = request.Create(
            subject,
            X509SignatureGenerator.CreateForECDsa(key),
            now.AddDays(-1),
            now.AddDays(1),
            BigInteger.One.ToByteArray()
        );

        return certificate.Export(X509ContentType.Pkcs12, password);
    }
}
