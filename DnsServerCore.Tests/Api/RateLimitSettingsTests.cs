using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Threading.Tasks;
using DnsServerCore.Dns;
using DnsServerCore.Tests.Auth;
using DnsServerCore.Tests.Blocking;
using DnsServerCore.Tests.EndToEnd;
using TechnitiumLibrary.Net;
using TechnitiumLibrary.Net.Dns;
using Xunit;

namespace DnsServerCore.Tests.Api;

/// <summary>
/// /api/v1/settings/rate-limiting. Loopback is never limited, so the query test sends each client's address in an
/// EDNS client subnet option, which the server believes from loopback once told to.
/// </summary>
public sealed class RateLimitSettingsTests : IClassFixture<RunningWebService>
{
    private const string Section = "rate-limiting";
    private const string Zone = "limits.test";
    private const string Name = "host." + Zone;
    private const int Limit = 3;
    private const int SampleMinutes = 2;
    private static readonly TimeSpan ReplyTimeout = TimeSpan.FromSeconds(10);

    private readonly WebServiceHarness _web;

    public RateLimitSettingsTests(RunningWebService running)
    {
        _web = running.Harness;
    }

    [Fact]
    public async Task TheSettings_AreReadAndReplaced()
    {
        JsonElement before = await SettingsCalls.GetAsync(_web, Section);

        try
        {
            object body = Body(
                [
                    new { prefixLength = 32, udpPerMinute = 600, tcpPerMinute = 200 },
                    new { prefixLength = 24, udpPerMinute = 6000, tcpPerMinute = 0 },
                ],
                [new { prefixLength = 128, udpPerMinute = 600, tcpPerMinute = 600 }],
                ["127.0.0.0/8", "192.168.1.2"],
                truncation: 100
            );
            V1Reply replaced = (await SettingsCalls.PutAsync(_web, Section, body)).Expect(HttpStatusCode.OK);

            JsonElement after = await SettingsCalls.GetAsync(_web, Section);
            Assert.Equal(replaced.Json.GetRawText(), after.GetRawText());
            JsonElement[] ipv4 = [.. after.GetProperty("ipv4Limits").EnumerateArray()];
            Assert.Equal([32, 24], ipv4.Select(static limit => limit.GetProperty("prefixLength").GetInt32()));
            Assert.Equal(200, ipv4[0].GetProperty("tcpPerMinute").GetInt32());
            Assert.Equal(["127.0.0.0/8", "192.168.1.2"], SettingsCalls.Strings(after.GetProperty("bypassNetworks")));

            DnsServer server = _web.DnsServer;
            Assert.Equal((600, 200), server.QpmPrefixLimitsIPv4[32]);
            Assert.Equal((6000, 0), server.QpmPrefixLimitsIPv4[24]);
            Assert.Equal((600, 600), server.QpmPrefixLimitsIPv6[128]);
            Assert.Equal(SampleMinutes, server.QpmLimitSampleMinutes);
            Assert.Equal(100, server.QpmLimitUdpTruncationPercentage);
            Assert.Equal(2, server.QpmLimitBypassList.Count);
        }
        finally
        {
            (await SettingsCalls.PutAsync(_web, Section, SettingsCalls.Editable(before))).Expect(HttpStatusCode.OK);
        }
    }

    [Fact]
    public async Task BadValues_AreRefusedPerField_AndChangeNothing()
    {
        JsonElement before = await SettingsCalls.GetAsync(_web, Section);

        IReadOnlyList<string> fields = await SettingsCalls.RefusedFieldsAsync(
            _web,
            Section,
            new
            {
                ipv4Limits = new object?[]
                {
                    new { prefixLength = 33, udpPerMinute = 1, tcpPerMinute = 1 },
                    new { prefixLength = 24, udpPerMinute = -1, tcpPerMinute = 1 },
                    new { prefixLength = 24, udpPerMinute = 1, tcpPerMinute = 1 },
                    null,
                },
                ipv6Limits = new[] { new { prefixLength = 129, udpPerMinute = 1, tcpPerMinute = 1 } },
                sampleMinutes = 0,
                udpTruncationPercent = 101,
                bypassNetworks = new[] { "everyone" },
            }
        );

        Assert.Equal(
            [
                "bypassNetworks", "ipv4Limits[0].prefixLength", "ipv4Limits[1].udpPerMinute",
                "ipv4Limits[2].prefixLength", "ipv4Limits[3]", "ipv6Limits[0].prefixLength", "sampleMinutes",
                "udpTruncationPercent",
            ],
            fields.Order(StringComparer.Ordinal)
        );
        await SettingsCalls.AssertUnchangedAsync(_web, Section, before);
    }

    [Fact]
    public async Task ALimitSaved_TruncatesAClientOverIt_ButNotOneOnTheBypassList()
    {
        JsonElement before = await SettingsCalls.GetAsync(_web, Section);
        DnsServer server = _web.DnsServer;
        LoopbackServer.AddZone(server, Zone, Name, "192.168.9.9");
        server.EnableEDnsClientSubnetSourceAddress = true;
        server.DnsReverseProxyNetworkACL = [NetworkAccessControl.Parse("127.0.0.0/8")];

        IPAddress limited = IPAddress.Parse("192.0.2.201");
        IPAddress bypassed = IPAddress.Parse("192.0.2.202");

        try
        {
            for (int i = 0; i < (Limit * SampleMinutes) + 2; i++)
            {
                Assert.False((await AskAsync(limited)).Truncation);
                Assert.False((await AskAsync(bypassed)).Truncation);
            }

            object body = Body(
                [new { prefixLength = 32, udpPerMinute = Limit, tcpPerMinute = Limit }],
                [],
                [bypassed.ToString()],
                truncation: 100
            );
            (await SettingsCalls.PutAsync(_web, Section, body)).Expect(HttpStatusCode.OK);

            await DnsRequest.WaitUntilAsync(
                () => server.HasQpmLimitExceeded(limited, DnsTransportProtocol.Udp),
                "the server to mark " + limited + " as over its limit"
            );

            DnsDatagram truncated = await AskAsync(limited);
            Assert.True(truncated.Truncation);
            Assert.Empty(truncated.Answer);

            DnsDatagram answered = await AskAsync(bypassed);
            Assert.False(answered.Truncation);
            Assert.Single(answered.Answer);
        }
        finally
        {
            (await SettingsCalls.PutAsync(_web, Section, SettingsCalls.Editable(before))).Expect(HttpStatusCode.OK);
            server.EnableEDnsClientSubnetSourceAddress = false;
            server.AuthZoneManager.DeleteZone(Zone);
        }
    }

    private async Task<DnsDatagram> AskAsync(IPAddress client)
    {
        DnsDatagram? response = await LoopbackServer.SendUdpAsync(
            _web.DnsServer.LocalEndPoints[0],
            LoopbackServer.Question(Name, client),
            ReplyTimeout
        );

        Assert.NotNull(response);
        return response;
    }

    private static object Body(object[] ipv4Limits, object[] ipv6Limits, string[] bypassNetworks, int truncation) =>
        new
        {
            ipv4Limits,
            ipv6Limits,
            sampleMinutes = SampleMinutes,
            udpTruncationPercent = truncation,
            bypassNetworks,
        };
}
