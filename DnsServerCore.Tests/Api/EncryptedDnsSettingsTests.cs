using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Threading.Tasks;
using DnsServerCore.Dns;
using DnsServerCore.Tests.Auth;
using DnsServerCore.Tests.Blocking;
using DnsServerCore.Tests.EndToEnd;
using Xunit;

namespace DnsServerCore.Tests.Api;

/// <summary>
/// /api/v1/settings/encrypted-dns. No test loads a certificate, since that needs one with a private key (see
/// AGENTS.md), so DNS over TLS, HTTPS, and QUIC are only switched, and the listener checked is plain HTTP.
/// </summary>
public sealed class EncryptedDnsSettingsTests : IClassFixture<RunningWebService>
{
    private const string Section = "encrypted-dns";

    private readonly WebServiceHarness _web;

    public EncryptedDnsSettingsTests(RunningWebService running)
    {
        _web = running.Harness;
    }

    [Fact]
    public async Task TheSettings_AreReadAndReplaced()
    {
        JsonElement before = await SettingsCalls.GetAsync(_web, Section);
        Assert.Equal(JsonValueKind.Null, before.GetProperty("certificatePath").ValueKind);
        Assert.Equal(JsonValueKind.Null, before.GetProperty("certificate").ValueKind);
        Assert.False(before.GetProperty("certificatePasswordSet").GetBoolean());

        try
        {
            Dictionary<string, object?> body = Body(dot: true, plainHttpDoh: false, plainHttpDohPort: 8053);
            body["certificatePassword"] = "ignored without a certificate";
            V1Reply replaced = (await SettingsCalls.PutAsync(_web, Section, body)).Expect(HttpStatusCode.OK);

            JsonElement after = await SettingsCalls.GetAsync(_web, Section);
            Assert.Equal(replaced.Json.GetRawText(), after.GetRawText());
            Assert.True(after.GetProperty("dot").GetBoolean());
            Assert.Equal(8853, after.GetProperty("dotPort").GetInt32());
            Assert.Equal(["192.168.1.2", "!10.0.0.0/8"], SettingsCalls.Strings(after.GetProperty("trustedProxies")));
            Assert.Equal("X-Forwarded-For", after.GetProperty("realIpHeader").GetString());
            Assert.DoesNotContain("ignored without", after.GetRawText(), StringComparison.Ordinal);

            DnsServer server = _web.DnsServer;
            Assert.True(server.EnableDnsOverTls);
            Assert.False(server.EnableDnsOverHttps);
            Assert.Equal(8853, server.DnsOverTlsPort);
            Assert.Equal(8443, server.DnsOverHttpsPort);
            Assert.True(server.EnableDnsOverUdpProxy);
            Assert.False(server.EnableDnsOverTcpProxy);
            Assert.Equal(5538, server.DnsOverUdpProxyPort);
            Assert.Equal("X-Forwarded-For", server.DnsOverHttpRealIpHeader);
            Assert.Null(server.DnsTlsCertificatePath);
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

        Dictionary<string, object?> body = Body(dot: false, plainHttpDoh: false, plainHttpDohPort: 853);
        body["dotPort"] = 53;
        body["dohPort"] = 853;
        body["doqPort"] = 0;
        body["proxyProtocolTcpPort"] = 65536;
        body["trustedProxies"] = new[] { "proxy.home" };
        body["realIpHeader"] = "X Real IP";
        body["certificatePath"] = "/etc/porter/dns.pem";
        body["doh"] = null;

        IReadOnlyList<string> fields = await SettingsCalls.RefusedFieldsAsync(_web, Section, body);
        Assert.Equal(
            [
                "certificatePath", "doh", "dohPort", "doqPort", "dotPort", "plainHttpDohPort", "proxyProtocolTcpPort",
                "realIpHeader", "trustedProxies",
            ],
            fields.Order(StringComparer.Ordinal)
        );
        await SettingsCalls.AssertUnchangedAsync(_web, Section, before);
    }

    [Fact]
    public async Task ACertificateThatWontLoad_IsRefused_AndChangesNothing()
    {
        JsonElement before = await SettingsCalls.GetAsync(_web, Section);
        Dictionary<string, object?> body = Body(dot: true, plainHttpDoh: false, plainHttpDohPort: 8053);
        body["certificatePath"] = "no-such-folder/dns.pfx";
        body["certificatePassword"] = "secret";

        V1Reply reply = (await SettingsCalls.PutAsync(_web, Section, body))
            .Expect(HttpStatusCode.UnprocessableEntity, "validation-failed");

        JsonElement messages = reply.Json.GetProperty("errors").GetProperty("certificatePath");
        Assert.Equal("No file is at this path.", messages[0].GetString());
        Assert.DoesNotContain("secret", reply.Json.GetRawText(), StringComparison.Ordinal);
        await SettingsCalls.AssertUnchangedAsync(_web, Section, before);
        Assert.False(_web.DnsServer.EnableDnsOverTls);
    }

    [Fact]
    public async Task PlainHttpDoh_StartsListeningOnItsPort()
    {
        JsonElement before = await SettingsCalls.GetAsync(_web, Section);
        int port = LoopbackPorts.Free();
        IPEndPoint endPoint = new(IPAddress.Loopback, port);
        Assert.False(await AcceptsAsync(endPoint));

        try
        {
            (await SettingsCalls.PutAsync(_web, Section, Body(dot: false, plainHttpDoh: true, plainHttpDohPort: port)))
                .Expect(HttpStatusCode.OK);

            await DnsRequest.WaitUntilAsync(() => AcceptsAsync(endPoint), "DNS over HTTP to listen on " + endPoint);
        }
        finally
        {
            (await SettingsCalls.PutAsync(_web, Section, SettingsCalls.Editable(before))).Expect(HttpStatusCode.OK);
        }

        await DnsRequest.WaitUntilAsync(
            async () => !await AcceptsAsync(endPoint),
            "DNS over HTTP to stop listening on " + endPoint
        );
    }

    private static async Task<bool> AcceptsAsync(IPEndPoint endPoint)
    {
        using TcpClient client = new();
        try
        {
            await client.ConnectAsync(endPoint, TestContext.Current.CancellationToken);
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
    }

    private static Dictionary<string, object?> Body(bool dot, bool plainHttpDoh, int plainHttpDohPort) =>
        new()
        {
            ["dot"] = dot,
            ["dotPort"] = 8853,
            ["doh"] = false,
            ["dohPort"] = 8443,
            ["doq"] = false,
            ["doqPort"] = 8853,
            ["certificatePath"] = null,
            ["plainHttpDoh"] = plainHttpDoh,
            ["plainHttpDohPort"] = plainHttpDohPort,
            ["proxyProtocolUdp"] = !plainHttpDoh,
            ["proxyProtocolUdpPort"] = 5538,
            ["proxyProtocolTcp"] = false,
            ["proxyProtocolTcpPort"] = 5538,
            ["trustedProxies"] = new[] { "192.168.1.2", "!10.0.0.0/8" },
            ["realIpHeader"] = "X-Forwarded-For",
        };
}
