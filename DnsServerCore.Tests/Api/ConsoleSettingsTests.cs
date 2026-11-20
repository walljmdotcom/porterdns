using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text.Json;
using System.Threading.Tasks;
using DnsServerCore.Tests.Auth;
using Xunit;

namespace DnsServerCore.Tests.Api;

/// <summary>
/// /api/v1/settings/console: where the console listens and how it serves HTTPS. These tests leave the console's
/// address alone; <see cref="FormerAddressTests"/> moves it. No test turns HTTPS on, since that would load or make a
/// certificate with a private key.
/// </summary>
public sealed class ConsoleSettingsTests : IClassFixture<RunningWebService>
{
    private const string Section = "console";

    private readonly WebServiceHarness _web;

    public ConsoleSettingsTests(RunningWebService running)
    {
        _web = running.Harness;
    }

    [Fact]
    public async Task TheSettings_AreRead_AndReplaced_WithoutARestart()
    {
        JsonElement before = await SettingsCalls.GetAsync(_web, Section);
        Assert.Equal(["127.0.0.1"], SettingsCalls.Strings(before.GetProperty("listenAddresses")));
        Assert.Equal(_web.BaseAddress.Port, before.GetProperty("httpPort").GetInt32());
        Assert.False(before.GetProperty("https").GetBoolean());
        Assert.Equal("file", before.GetProperty("certificate").GetString());
        Assert.Equal(JsonValueKind.Null, before.GetProperty("certificatePath").ValueKind);
        Assert.False(before.GetProperty("certificatePasswordSet").GetBoolean());
        Assert.Equal(JsonValueKind.Null, before.GetProperty("loadedCertificate").ValueKind);
        Assert.Equal("X-Real-IP", before.GetProperty("realIpHeader").GetString());
        Assert.Equal("'none'", before.GetProperty("frameAncestors").GetString());

        Dictionary<string, object?> body = SettingsCalls.Editable(before);
        body["trustedProxies"] = new[] { "127.0.0.0/8", "!10.0.0.0/8", "192.168.1.2" };
        body["realIpHeader"] = "X-Forwarded-For";
        body["frameAncestors"] = "'self'   https://grafana.home *.home:8443";
        body["redirectHttp"] = true;
        Task restartBefore = _web.WebService.LastRestart;

        try
        {
            V1Reply reply = (await SettingsCalls.PutAsync(_web, Section, body)).Expect(HttpStatusCode.OK);

            Assert.Equal(
                "'self' https://grafana.home *.home:8443",
                reply.Json.GetProperty("frameAncestors").GetString()
            );
            Assert.Equal(
                ["127.0.0.0/8", "!10.0.0.0/8", "192.168.1.2"],
                SettingsCalls.Strings(reply.Json.GetProperty("trustedProxies"))
            );
            Assert.True(reply.Json.GetProperty("redirectHttp").GetBoolean());
            Assert.Equal(reply.Json.GetRawText(), (await SettingsCalls.GetAsync(_web, Section)).GetRawText());

            // HTTPS is off, so neither the redirect nor anything else here needs the listeners restarted.
            Assert.Same(restartBefore, _web.WebService.LastRestart);

            PageReply page = await _web.PageAsync(HttpMethod.Get, "/console/");
            Assert.EndsWith(
                "frame-ancestors 'self' https://grafana.home *.home:8443",
                page.Header("Content-Security-Policy"),
                StringComparison.Ordinal
            );
            Assert.Null(page.Header("X-Frame-Options"));
        }
        finally
        {
            (await SettingsCalls.PutAsync(_web, Section, SettingsCalls.Editable(before))).Expect(HttpStatusCode.OK);
        }
    }

    /// <summary>A self-signed key is made only while HTTPS is on, so picking the option alone writes no file.</summary>
    [Fact]
    public async Task SelfSigned_WithHttpsOff_RoundTrips_AndMakesNoCertificate()
    {
        JsonElement before = await SettingsCalls.GetAsync(_web, Section);
        Dictionary<string, object?> body = SettingsCalls.Editable(before);
        body["certificate"] = "selfSigned";
        body["certificatePath"] = "ignored.pfx";

        try
        {
            V1Reply reply = (await SettingsCalls.PutAsync(_web, Section, body)).Expect(HttpStatusCode.OK);

            Assert.Equal("selfSigned", reply.Json.GetProperty("certificate").GetString());
            Assert.Equal(JsonValueKind.Null, reply.Json.GetProperty("certificatePath").ValueKind);
            Assert.Equal(JsonValueKind.Null, reply.Json.GetProperty("loadedCertificate").ValueKind);
            Assert.False(File.Exists(Path.Combine(_web.WebService.ConfigFolder, "self-signed-cert.pfx")));
        }
        finally
        {
            (await SettingsCalls.PutAsync(_web, Section, SettingsCalls.Editable(before))).Expect(HttpStatusCode.OK);
        }
    }

    public static readonly TheoryData<string, object?> BadFields = new()
    {
        { "listenAddresses", new[] { "not-an-address" } },
        { "listenAddresses", Array.Empty<string>() },
        { "listenAddresses", null },
        { "httpPort", 0 },
        { "httpsPort", 70000 },
        { "https", null },
        { "certificate", "sameAsDns" },
        { "certificatePath", "console.pem" },
        { "certificatePath", "no-such-folder/console.pfx" },
        { "certificatePassword", new string('x', 256) },
        { "trustedProxies", new[] { "nope" } },
        { "realIpHeader", "X Real IP" },
        { "realIpHeader", "" },
        { "frameAncestors", "'self'; script-src *" },
        { "frameAncestors", "'none' 'self'" },
        { "frameAncestors", "javascript:alert(1)" },
        { "frameAncestors", "" },
    };

    [Theory]
    [MemberData(nameof(BadFields))]
    public async Task ABadField_IsRefusedUnderItsName_AndChangesNothing(string field, object? value)
    {
        JsonElement before = await SettingsCalls.GetAsync(_web, Section);
        Dictionary<string, object?> body = SettingsCalls.Editable(before);
        body[field] = value;

        IReadOnlyList<string> refused = await SettingsCalls.RefusedFieldsAsync(_web, Section, body);

        Assert.Equal([field], refused);
        await SettingsCalls.AssertUnchangedAsync(_web, Section, before);
    }

    [Fact]
    public async Task Https_NeedsACertificate_AndItsOwnPort()
    {
        JsonElement before = await SettingsCalls.GetAsync(_web, Section);
        Dictionary<string, object?> body = SettingsCalls.Editable(before);
        body["https"] = true;
        body["httpsPort"] = before.GetProperty("httpPort").GetInt32();

        IReadOnlyList<string> refused = await SettingsCalls.RefusedFieldsAsync(_web, Section, body);

        Assert.Equal(["certificatePath", "httpsPort"], refused.Order(StringComparer.Ordinal));
        await SettingsCalls.AssertUnchangedAsync(_web, Section, before);
    }

    [Fact]
    public async Task APortAnotherProgramHolds_IsPortInUse_AndChangesNothing()
    {
        JsonElement before = await SettingsCalls.GetAsync(_web, Section);
        using Socket taken = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        taken.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        taken.Listen();
        int port = ((IPEndPoint)(taken.LocalEndPoint ?? throw new InvalidOperationException("Not bound."))).Port;

        Dictionary<string, object?> body = SettingsCalls.Editable(before);
        body["httpPort"] = port;
        V1Reply reply = await SettingsCalls.PutAsync(_web, Section, body);

        reply.Expect(HttpStatusCode.Conflict, "port-in-use");
        Assert.True(reply.Json.GetProperty("errors").TryGetProperty("httpPort", out _), reply.ToString());
        await SettingsCalls.AssertUnchangedAsync(_web, Section, before);
        Assert.Equal(_web.BaseAddress.Port, _web.WebService.WebServiceHttpPort);
    }
}
