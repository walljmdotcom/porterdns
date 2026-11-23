using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using DnsServerCore.Api;
using DnsServerCore.Dns;
using DnsServerCore.Tests.Auth;
using TechnitiumLibrary.Net;
using TechnitiumLibrary.Net.Dns;
using TechnitiumLibrary.Net.Dns.ClientConnection;
using Xunit;

namespace DnsServerCore.Tests.Api;

/// <summary>
/// Each settings change is in porter.db when its call returns, and a restart reads it back. Loading the DNS settings
/// and changing the IPv6 mode both touch process-wide statics (the outbound source addresses, the excluded UDP
/// ports, and the UDP socket pool), so this runs alone and puts them back.
/// </summary>
[Collection(nameof(ProcessWideStateCollection))]
public sealed class SettingsPersistenceTests : IDisposable
{
    private const string TransferKeySecret = "c2VjcmV0LXNlY3JldC1zZWNyZXQtc2VjcmV0IQ==";

    private readonly IReadOnlyList<NetworkAddress> _ipv4SourceAddresses = DnsClientConnection.IPv4SourceAddresses;
    private readonly IReadOnlyList<NetworkAddress> _ipv6SourceAddresses = DnsClientConnection.IPv6SourceAddresses;
    private readonly ushort[] _socketPoolExcludedPorts = UdpClientConnection.SocketPoolExcludedPorts;

    public void Dispose()
    {
        DnsClientConnection.IPv4SourceAddresses = _ipv4SourceAddresses;
        DnsClientConnection.IPv6SourceAddresses = _ipv6SourceAddresses;
        UdpClientConnection.SocketPoolExcludedPorts = _socketPoolExcludedPorts;
    }

    [Fact]
    public async Task EverySection_IsInPorterDbWhenItsPutReturns_AndSurvivesARestart()
    {
        await using WebServiceHarness web = await WebServiceHarness.StartAsync();
        Dictionary<string, JsonElement> saved = await ChangeEverySectionAsync(web);

        await web.WebService.StopAsync();
        await web.WebService.StartAsync(throwIfBindFails: true);

        foreach ((string section, JsonElement expected) in saved)
        {
            JsonElement after = await SettingsCalls.GetAsync(web, section);
            JsonElement compared = section == "tsig-keys" ? after.GetProperty("keys") : after;
            Assert.True(
                expected.GetRawText() == compared.GetRawText(),
                section + " was " + expected.GetRawText() + " and came back " + compared.GetRawText()
            );
        }

        Assert.Equal("saved.home", web.DnsServer.ServerDomain);
        Assert.Equal(TransferKeySecret, Assert.Single(web.DnsServer.TsigKeys.Values).SharedSecret);
    }

    /// <summary>The old API's settings call puts DNS, console, and log settings in porter.db before it returns.</summary>
    [Fact]
    public async Task TheOldApisSettingsCall_IsInPorterDbWhenItReturns_AndSurvivesARestart()
    {
        await using WebServiceHarness web = await WebServiceHarness.StartAsync();

        (await web.CallAsync(
            "/api/settings/set",
            await web.AdminTokenAsync(),
            ("dnsServerDomain", "old-api.home"),
            ("maxLogFileDays", "42"),
            ("webServiceRealIpHeader", "X-Old-Api-IP")
        )).EnsureOk();

        string folder = web.WebService.ConfigFolder;
        Assert.Equal("old-api.home", await ValueAsync(folder, "SELECT server_domain FROM settings_server"));
        Assert.Equal(42L, await ValueAsync(folder, "SELECT max_log_file_days FROM settings_server_log"));
        Assert.Equal("X-Old-Api-IP", await ValueAsync(folder, "SELECT real_ip_header FROM settings_console"));

        await web.WebService.StopAsync();
        await web.WebService.StartAsync(throwIfBindFails: true);

        JsonElement server = await SettingsCalls.GetAsync(web, "server");
        JsonElement console = await SettingsCalls.GetAsync(web, "console");
        Assert.Equal("old-api.home", server.GetProperty("serverName").GetString());
        Assert.Equal("X-Old-Api-IP", console.GetProperty("realIpHeader").GetString());
        Assert.Equal(42, ((IApiHost)web.WebService).Log.MaxLogFileDays);
    }

    /// <summary>A start over damaged settings fails, rather than run on defaults that would hide the damage.</summary>
    [Fact]
    public async Task DamagedSettings_FailTheStart()
    {
        await using WebServiceHarness web = await WebServiceHarness.StartAsync();
        await web.WebService.StopAsync();
        await AuthStore.RowsAsync(web.WebService.ConfigFolder, "DELETE FROM settings_recursion");

        InvalidDataException refused = await Assert.ThrowsAsync<InvalidDataException>(
            () => web.WebService.StartAsync(throwIfBindFails: true)
        );

        Assert.Contains(
            "porter.db's settings are damaged: it has no recursion settings",
            refused.Message,
            StringComparison.Ordinal
        );
    }

    /// <summary>Puts every section, checks porter.db after each, and returns what each PUT answered.</summary>
    private static async Task<Dictionary<string, JsonElement>> ChangeEverySectionAsync(WebServiceHarness web)
    {
        string folder = web.WebService.ConfigFolder;
        Dictionary<string, JsonElement> saved = [];

        string[] listen = SettingsCalls.Strings(
            (await SettingsCalls.GetAsync(web, "server")).GetProperty("listenAddresses")
        );

        // Off would rebuild the socket pool without IPv6; prefer and whenAvailable both keep it.
        string ipv6 = web.DnsServer.IPv6Mode == IPv6Mode.Preferred ? "whenAvailable" : "prefer";

        saved["recursion"] = await PutAsync(web, "recursion", new
        {
            allow = "listed",
            allowedFrom = new[] { "192.168.40.0/24", "!192.168.40.7" },
            dnssecValidation = false,
            qnameMinimization = false,
            randomizeCase = true,
            retries = 4,
            timeoutMs = 3000,
            concurrency = 1,
            maxStackCount = 12,
        });
        Assert.Equal(4L, await ValueAsync(folder, "SELECT retries FROM settings_recursion"));
        Assert.Equal(
            1L,
            await ValueAsync(folder, "SELECT deny FROM settings_recursion_allowed_from WHERE position = 1")
        );

        saved["cache"] = await PutAsync(web, "cache", new
        {
            maxEntries = 4242,
            minimumTtl = 42,
            maximumTtl = 4200,
            negativeTtl = 420,
            serveStale = false,
            serveStaleMaxSeconds = 4000,
            prefetch = false,
        });
        Assert.Equal(4242L, await ValueAsync(folder, "SELECT maximum_entries FROM settings_cache"));

        saved["server"] = await PutAsync(web, "server", new
        {
            serverName = "saved.home",
            listenAddresses = listen,
            ipv6,
            udpPayloadSize = 1400,
            defaultRecordTtl = 4300,
            zoneDefaults = new
            {
                nsTtl = 4400,
                soaTtl = 4500,
                responsiblePerson = "saved@saved.home",
                minimumRefreshSeconds = 460,
                minimumRetrySeconds = 470,
            },
            transferAllowedFrom = new[] { "10.4.0.0/16" },
            notifyAllowedFrom = new[] { "10.5.0.1" },
        });
        Assert.Equal("saved.home", await ValueAsync(folder, "SELECT server_domain FROM settings_server"));
        Assert.Equal(16L, await ValueAsync(folder, "SELECT prefix_length FROM settings_server_transfer_networks"));

        saved["encrypted-dns"] = await PutAsync(web, "encrypted-dns", new
        {
            dot = true,
            dotPort = 9853,
            doh = true,
            dohPort = 9443,
            doq = false,
            doqPort = 9853,
            certificatePath = (string?)null,
            plainHttpDoh = false,
            plainHttpDohPort = 9053,
            proxyProtocolUdp = false,
            proxyProtocolUdpPort = 9538,
            proxyProtocolTcp = false,
            proxyProtocolTcpPort = 9539,
            trustedProxies = new[] { "10.6.0.0/16" },
            realIpHeader = "X-Saved-IP",
        });
        Assert.Equal(9853L, await ValueAsync(folder, "SELECT dot_port FROM settings_encrypted_dns"));

        saved["rate-limiting"] = await PutAsync(web, "rate-limiting", new
        {
            ipv4Limits = new[] { new { prefixLength = 30, udpPerMinute = 70, tcpPerMinute = 71 } },
            ipv6Limits = new[] { new { prefixLength = 60, udpPerMinute = 72, tcpPerMinute = 73 } },
            sampleMinutes = 7,
            udpTruncationPercent = 74,
            bypassNetworks = new[] { "10.7.0.0/16" },
        });
        Assert.Equal(7L, await ValueAsync(folder, "SELECT sample_minutes FROM settings_rate_limiting"));
        Assert.Equal(73L, await ValueAsync(folder, "SELECT tcp_per_minute FROM settings_rate_limits WHERE family = 6"));

        saved["tsig-keys"] = (await PutAsync(web, "tsig-keys", new
        {
            keys = new[] { new { name = "saved-key", algorithm = "hmac-sha384", secret = TransferKeySecret } },
        })).GetProperty("keys");
        Assert.Equal(TransferKeySecret, await ValueAsync(folder, "SELECT secret FROM settings_tsig_keys"));

        // The listeners stay as they are, so the console keeps answering where the harness calls it.
        Dictionary<string, object?> console = SettingsCalls.Editable(await SettingsCalls.GetAsync(web, "console"));
        console["trustedProxies"] = new[] { "127.0.0.0/8", "!10.8.0.1", "10.8.0.0/16" };
        console["frameAncestors"] = "'self'";
        saved["console"] = await PutAsync(web, "console", console);
        Assert.Equal("'self'", await ValueAsync(folder, "SELECT frame_ancestors FROM settings_console"));
        Assert.Equal(
            1L,
            await ValueAsync(folder, "SELECT deny FROM settings_console_trusted_proxies WHERE position = 1")
        );

        return saved;
    }

    private static async Task<JsonElement> PutAsync(WebServiceHarness web, string section, object body) =>
        (await SettingsCalls.PutAsync(web, section, body)).Expect(HttpStatusCode.OK).Json;

    /// <summary>The one value a query reads from porter.db, on its own connection.</summary>
    private static async Task<object?> ValueAsync(string configFolder, string sql) =>
        Assert.Single(Assert.Single(await AuthStore.RowsAsync(configFolder, sql)));
}
