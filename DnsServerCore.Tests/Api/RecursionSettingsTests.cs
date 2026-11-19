using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Threading.Tasks;
using DnsServerCore.Dns;
using DnsServerCore.Tests.Auth;
using DnsServerCore.Tests.EndToEnd;
using TechnitiumLibrary.Net;
using TechnitiumLibrary.Net.Dns;
using Xunit;

namespace DnsServerCore.Tests.Api;

/// <summary>/api/v1/settings/recursion: who may recurse, and how the resolver asks.</summary>
public sealed class RecursionSettingsTests : IClassFixture<RunningWebService>
{
    private const string Section = "recursion";

    // Not under .test, which the server answers itself as a locally served zone.
    private const string Upstream = "recursion.porter-upstream.net";
    private static readonly TimeSpan ReplyTimeout = TimeSpan.FromSeconds(10);

    private readonly WebServiceHarness _web;

    public RecursionSettingsTests(RunningWebService running)
    {
        _web = running.Harness;
    }

    [Fact]
    public async Task TheSettings_AreReadAndReplaced()
    {
        JsonElement before = await SettingsCalls.GetAsync(_web, Section);
        Assert.Equal("nobody", before.GetProperty("allow").GetString());

        object body = Body("listed", ["192.168.1.0/24", "!192.168.1.9"]);
        V1Reply replaced = (await SettingsCalls.PutAsync(_web, Section, body)).Expect(HttpStatusCode.OK);

        JsonElement after = await SettingsCalls.GetAsync(_web, Section);
        Assert.Equal(replaced.Json.GetRawText(), after.GetRawText());
        Assert.Equal("listed", after.GetProperty("allow").GetString());
        Assert.Equal(["192.168.1.0/24", "!192.168.1.9"], SettingsCalls.Strings(after.GetProperty("allowedFrom")));
        Assert.Equal(3, after.GetProperty("retries").GetInt32());
        Assert.Equal(2500, after.GetProperty("timeoutMs").GetInt32());

        DnsServer server = _web.DnsServer;
        Assert.Equal(DnsServerRecursion.UseSpecifiedNetworkACL, server.Recursion);
        Assert.False(server.DnssecValidation);
        Assert.False(server.QnameMinimization);
        Assert.True(server.RandomizeName);
        Assert.Equal(3, server.ResolverRetries);
        Assert.Equal(2500, server.ResolverTimeout);
        Assert.Equal(3, server.ResolverConcurrency);
        Assert.Equal(20, server.ResolverMaxStackCount);

        (await SettingsCalls.PutAsync(_web, Section, Body("nobody", []))).Expect(HttpStatusCode.OK);
        Assert.Empty((await SettingsCalls.GetAsync(_web, Section)).GetProperty("allowedFrom").EnumerateArray());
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
                allow = "everyone",
                allowedFrom = new[] { "192.168.1.0/33", "not-a-network" },
                dnssecValidation = true,
                qnameMinimization = true,
                randomizeCase = true,
                retries = 11,
                timeoutMs = 999,
                concurrency = 5,
                maxStackCount = 9,
            }
        );

        Assert.Equal(
            ["allow", "allowedFrom", "concurrency", "maxStackCount", "retries", "timeoutMs"],
            fields.Order(StringComparer.Ordinal)
        );
        await SettingsCalls.AssertUnchangedAsync(_web, Section, before);

        IReadOnlyList<string> missing = await SettingsCalls.RefusedFieldsAsync(
            _web,
            Section,
            new { allow = "anyone", allowedFrom = Array.Empty<string>() }
        );
        Assert.Contains("dnssecValidation", missing);
        Assert.Contains("retries", missing);
        await SettingsCalls.AssertUnchangedAsync(_web, Section, before);
    }

    [Fact]
    public async Task TheAllowedNetworks_DecideWhoGetsRecursiveAnswers()
    {
        await using FakeUpstream upstream = new();
        upstream.AnswerEveryName("203.0.113.9", 300);

        DnsServer server = _web.DnsServer;
        server.Forwarders = [new NameServerAddress(upstream.EndPoint, DnsTransportProtocol.Udp)];
        server.EnableEDnsClientSubnetSourceAddress = true;
        server.DnsReverseProxyNetworkACL = [NetworkAccessControl.Parse("127.0.0.0/8")];

        try
        {
            // The first entry that matches decides, so the refused address comes before its network.
            (await SettingsCalls.PutAsync(_web, Section, Body("listed", ["!192.0.2.66", "192.0.2.0/24"])))
                .Expect(HttpStatusCode.OK);

            Assert.Equal(DnsResponseCode.NoError, await AskAsync("a." + Upstream, "192.0.2.10"));
            Assert.Equal(DnsResponseCode.Refused, await AskAsync("b." + Upstream, "192.0.2.66"));
            Assert.Equal(DnsResponseCode.Refused, await AskAsync("c." + Upstream, "198.51.100.7"));

            (await SettingsCalls.PutAsync(_web, Section, Body("nobody", ["192.0.2.0/24"]))).Expect(HttpStatusCode.OK);
            Assert.Equal(DnsResponseCode.Refused, await AskAsync("d." + Upstream, "192.0.2.10"));

            (await SettingsCalls.PutAsync(_web, Section, Body("anyone", []))).Expect(HttpStatusCode.OK);
            Assert.Equal(DnsResponseCode.NoError, await AskAsync("e." + Upstream, "198.51.100.7"));
        }
        finally
        {
            (await SettingsCalls.PutAsync(_web, Section, Body("nobody", []))).Expect(HttpStatusCode.OK);
            server.Forwarders = null;
            server.EnableEDnsClientSubnetSourceAddress = false;
        }
    }

    private async Task<DnsResponseCode> AskAsync(string name, string client)
    {
        DnsDatagram? response = await LoopbackServer.SendUdpAsync(
            _web.DnsServer.LocalEndPoints[0],
            LoopbackServer.Question(name, IPAddress.Parse(client)),
            ReplyTimeout
        );

        Assert.NotNull(response);
        return response.RCODE;
    }

    private static object Body(string allow, string[] allowedFrom) =>
        new
        {
            allow,
            allowedFrom,
            dnssecValidation = false,
            qnameMinimization = false,
            randomizeCase = true,
            retries = 3,
            timeoutMs = 2500,
            concurrency = 3,
            maxStackCount = 20,
        };
}
