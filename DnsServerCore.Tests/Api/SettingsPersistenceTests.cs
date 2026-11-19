using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using DnsServerCore.Api;
using DnsServerCore.Dns;
using DnsServerCore.Tests.Auth;
using DnsServerCore.Tests.Blocking;
using DnsServerCore.Tests.Config;
using TechnitiumLibrary.Net;
using TechnitiumLibrary.Net.Dns;
using TechnitiumLibrary.Net.Dns.ClientConnection;
using Xunit;

namespace DnsServerCore.Tests.Api;

/// <summary>
/// Each settings section's change reaches dns.config through the server's own save, so a server that loads the
/// file has it. Loading dns.config and changing the IPv6 mode both touch process-wide statics (the outbound source
/// addresses, the excluded UDP ports, and the UDP socket pool), so this runs alone and puts them back.
/// </summary>
[Collection(nameof(ProcessWideStateCollection))]
public sealed class SettingsPersistenceTests
{
    private const string TransferKeySecret = "c2VjcmV0LXNlY3JldC1zZWNyZXQtc2VjcmV0IQ==";

    [Fact]
    public async Task EverySection_IsSavedToDnsConfig()
    {
        IReadOnlyList<NetworkAddress> ipv4SourceAddresses = DnsClientConnection.IPv4SourceAddresses;
        IReadOnlyList<NetworkAddress> ipv6SourceAddresses = DnsClientConnection.IPv6SourceAddresses;
        ushort[] socketPoolExcludedPorts = UdpClientConnection.SocketPoolExcludedPorts;

        try
        {
            await using WebServiceHarness web = await WebServiceHarness.StartAsync();
            await ChangeEverySectionAsync(web);
            await AssertSavedAsync(web);
        }
        finally
        {
            DnsClientConnection.IPv4SourceAddresses = ipv4SourceAddresses;
            DnsClientConnection.IPv6SourceAddresses = ipv6SourceAddresses;
            UdpClientConnection.SocketPoolExcludedPorts = socketPoolExcludedPorts;
        }
    }

    private static async Task ChangeEverySectionAsync(WebServiceHarness web)
    {
        string[] listen = SettingsCalls.Strings(
            (await SettingsCalls.GetAsync(web, "server")).GetProperty("listenAddresses")
        );
        DnsServer server = web.DnsServer;
        IPv6Mode ipv6 = server.IPv6Mode;

        // Off would rebuild the socket pool without IPv6; prefer and whenAvailable both keep it.
        string newIpv6 = ipv6 == IPv6Mode.Preferred ? "whenAvailable" : "prefer";

        (await SettingsCalls.PutAsync(web, "recursion", new
        {
            allow = "listed",
            allowedFrom = new[] { "192.168.40.0/24" },
            dnssecValidation = false,
            qnameMinimization = false,
            randomizeCase = false,
            retries = 4,
            timeoutMs = 3000,
            concurrency = 1,
            maxStackCount = 12,
        })).Expect(HttpStatusCode.OK);

        (await SettingsCalls.PutAsync(web, "cache", new
        {
            maxEntries = 4242,
            minimumTtl = 42,
            maximumTtl = 4200,
            negativeTtl = 420,
            serveStale = false,
            serveStaleMaxSeconds = 4000,
            prefetch = false,
        })).Expect(HttpStatusCode.OK);

        (await SettingsCalls.PutAsync(web, "server", new
        {
            serverName = "saved.home",
            listenAddresses = listen,
            ipv6 = newIpv6,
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
        })).Expect(HttpStatusCode.OK);

        (await SettingsCalls.PutAsync(web, "encrypted-dns", new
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
        })).Expect(HttpStatusCode.OK);

        (await SettingsCalls.PutAsync(web, "rate-limiting", new
        {
            ipv4Limits = new[] { new { prefixLength = 30, udpPerMinute = 70, tcpPerMinute = 71 } },
            ipv6Limits = new[] { new { prefixLength = 60, udpPerMinute = 72, tcpPerMinute = 73 } },
            sampleMinutes = 7,
            udpTruncationPercent = 74,
            bypassNetworks = new[] { "10.7.0.0/16" },
        })).Expect(HttpStatusCode.OK);

        (await SettingsCalls.PutAsync(web, "tsig-keys", new
        {
            keys = new[] { new { name = "saved-key", algorithm = "hmac-sha384", secret = TransferKeySecret } },
        })).Expect(HttpStatusCode.OK);
    }

    private static async Task AssertSavedAsync(WebServiceHarness web)
    {
        string dnsConfig = Path.Combine(((IApiHost)web.WebService).ConfigFolder, "dns.config");
        using ConfigFolder folder = new();
        await using LogManager log = new(false, folder.Path);
        await using DnsServer loaded = ServerConfigCompatibilityTests.NewServer(folder, log);

        // The server saves a few seconds after a change.
        await DnsRequest.WaitUntilAsync(
            () =>
            {
                using FileStream stream = File.OpenRead(dnsConfig);
                loaded.LoadConfig(stream);
                return loaded.ServerDomain == "saved.home";
            },
            "dns.config to hold the new settings",
            TimeSpan.FromSeconds(30)
        );

        Assert.Equal(DnsServerRecursion.UseSpecifiedNetworkACL, loaded.Recursion);
        Assert.Equal(["192.168.40.0/24"], loaded.RecursionNetworkACL.Select(static entry => entry.ToString()));
        Assert.False(loaded.DnssecValidation);
        Assert.Equal(4, loaded.ResolverRetries);
        Assert.Equal(12, loaded.ResolverMaxStackCount);

        Assert.Equal(4242, loaded.CacheZoneManager.MaximumEntries);
        Assert.Equal(42u, loaded.CacheZoneManager.MinimumRecordTtl);
        Assert.Equal(4000u, loaded.CacheZoneManager.ServeStaleTtl);
        Assert.False(loaded.EnableCachePrefetch);

        Assert.Equal(web.DnsServer.IPv6Mode, loaded.IPv6Mode);
        Assert.Equal(1400, loaded.UdpPayloadSize);
        Assert.Equal(4300u, loaded.AuthZoneManager.DefaultRecordTtl);
        Assert.Equal(470u, loaded.AuthZoneManager.MinSoaRetry);
        Assert.Equal("saved@saved.home", loaded.ResponsiblePerson.Address);
        Assert.Equal(["10.4.0.0/16"], loaded.ZoneTransferAllowedNetworks.Select(static n => n.ToString()));

        Assert.True(loaded.EnableDnsOverTls);
        Assert.Equal(9443, loaded.DnsOverHttpsPort);
        Assert.Equal("X-Saved-IP", loaded.DnsOverHttpRealIpHeader);
        Assert.Equal(["10.6.0.0/16"], loaded.DnsReverseProxyNetworkACL.Select(static entry => entry.ToString()));

        Assert.Equal((70, 71), loaded.QpmPrefixLimitsIPv4[30]);
        Assert.Equal((72, 73), loaded.QpmPrefixLimitsIPv6[60]);
        Assert.Equal(7, loaded.QpmLimitSampleMinutes);
        Assert.Equal(74, loaded.QpmLimitUdpTruncationPercentage);

        TsigKey key = Assert.Single(loaded.TsigKeys.Values);
        Assert.Equal("saved-key", key.KeyName);
        Assert.Equal(TransferKeySecret, key.SharedSecret);
        Assert.Equal(TsigAlgorithm.HMAC_SHA384, key.Algorithm);
    }
}
