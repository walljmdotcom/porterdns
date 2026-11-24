using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using DnsServerCore.Api;
using DnsServerCore.Dns;
using DnsServerCore.Tests.Auth;
using DnsServerCore.Tests.Devices;
using TechnitiumLibrary.Net.Dns;
using Xunit;

namespace DnsServerCore.Tests.Api;

/// <summary>
/// /api/v1/settings/forwarders: a protocol per forwarder, the switch that sets them aside, the proxy and its
/// write-only password, each forwarder's health, and the presets. Each test has a server of its own.
/// </summary>
public sealed class ForwarderSettingsTests
{
    private const string Section = "forwarders";

    [Fact]
    public async Task ForwardersKeepTheirOwnProtocols_AndTheSwitchSetsThemAsideWithoutLosingThem()
    {
        await using WebServiceHarness web = await WebServiceHarness.StartAsync();

        JsonElement fresh = await SettingsCalls.GetAsync(web, Section);
        Assert.Empty(fresh.GetProperty("forwarders").EnumerateArray());
        Assert.True(fresh.GetProperty("resolveFromRoot").GetBoolean());
        Assert.Equal(3, fresh.GetProperty("retries").GetInt32());
        Assert.Equal(2000, fresh.GetProperty("timeoutMs").GetInt32());
        Assert.Equal("none", fresh.GetProperty("proxy").GetProperty("type").GetString());

        object[] forwarders =
        [
            new { protocol = "udp", address = "192.0.2.1" },
            new { protocol = "tls", address = "dns.example (192.0.2.2:853)" },
            new { protocol = "https", address = "https://dns.example/dns-query (192.0.2.3)" },
        ];
        JsonElement saved = (await SettingsCalls.PutAsync(web, Section, Body(forwarders)))
            .Expect(HttpStatusCode.OK).Json;
        Assert.False(saved.GetProperty("resolveFromRoot").GetBoolean());
        Assert.Equal(
            ["udp 192.0.2.1", "tls dns.example (192.0.2.2:853)", "https https://dns.example/dns-query (192.0.2.3)"],
            Listed(saved)
        );
        Assert.Equal(
            [DnsTransportProtocol.Udp, DnsTransportProtocol.Tls, DnsTransportProtocol.Https],
            web.DnsServer.Forwarders.Select(static forwarder => forwarder.Protocol)
        );
        Assert.Equal(4, saved.GetProperty("concurrency").GetInt32());
        Assert.True(web.DnsServer.ConcurrentForwarding);

        // The switch takes the forwarders from the engine and keeps the list, through a restart too.
        (await SettingsCalls.PutAsync(web, Section, Body(forwarders, resolveFromRoot: true, concurrency: 1)))
            .Expect(HttpStatusCode.OK);
        Assert.Null(web.DnsServer.Forwarders);
        Assert.False(web.DnsServer.ConcurrentForwarding);

        await web.RestartAsync();
        Assert.Null(web.DnsServer.Forwarders);
        JsonElement aside = await SettingsCalls.GetAsync(web, Section);
        Assert.True(aside.GetProperty("resolveFromRoot").GetBoolean());
        Assert.Equal(3, aside.GetProperty("forwarders").GetArrayLength());
        Assert.Equal(1, aside.GetProperty("concurrency").GetInt32());

        (await SettingsCalls.PutAsync(web, Section, Body(forwarders))).Expect(HttpStatusCode.OK);
        Assert.Equal(3, web.DnsServer.Forwarders?.Count);
    }

    [Fact]
    public async Task ABadBody_IsRefusedFieldByField_AndChangesNothing()
    {
        await using WebServiceHarness web = await WebServiceHarness.StartAsync();
        object[] one = [new { protocol = "udp", address = "192.0.2.1" }];
        (await SettingsCalls.PutAsync(web, Section, Body(one))).Expect(HttpStatusCode.OK);

        object[] bad =
        [
            new { protocol = "carrier-pigeon", address = "192.0.2.1" },
            new { protocol = "udp", address = "not a server!" },
            new { protocol = "tls", address = " " },
        ];
        V1Reply refused = await SettingsCalls.PutAsync(
            web,
            Section,
            Body(bad, retries: 0, timeoutMs: 500, concurrency: 11, proxy: new { type = "tor" })
        );
        refused.Expect(HttpStatusCode.UnprocessableEntity, "validation-failed");
        JsonElement errors = refused.Json.GetProperty("errors");
        foreach (string field in (string[])
            [
                "forwarders[0].protocol", "forwarders[1].address", "forwarders[2].address", "retries", "timeoutMs",
                "concurrency", "proxy.type",
            ])
        {
            Assert.True(errors.TryGetProperty(field, out _), field + " in " + errors.GetRawText());
        }

        V1Reply none = await SettingsCalls.PutAsync(web, Section, Body([]));
        Assert.True(none.Json.GetProperty("errors").TryGetProperty("forwarders", out _));

        V1Reply noPort = await SettingsCalls.PutAsync(
            web,
            Section,
            Body(one, proxy: new { type = "http", address = "", bypass = new[] { "ok.test" } })
        );
        JsonElement proxyErrors = noPort.Json.GetProperty("errors");
        Assert.True(proxyErrors.TryGetProperty("proxy.address", out _));
        Assert.True(proxyErrors.TryGetProperty("proxy.port", out _));

        Assert.Equal(["udp 192.0.2.1"], Listed(await SettingsCalls.GetAsync(web, Section)));
        Assert.Null(web.DnsServer.Proxy);

        // With no forwarders the root is the only way to resolve, so the switch may be on with none listed.
        (await SettingsCalls.PutAsync(web, Section, Body([], resolveFromRoot: true))).Expect(HttpStatusCode.OK);
        Assert.Null(web.DnsServer.Forwarders);
    }

    [Fact]
    public async Task TheProxysPassword_IsWriteOnly_AndKeptWhileItsAccountIs()
    {
        await using WebServiceHarness web = await WebServiceHarness.StartAsync();
        object[] one = [new { protocol = "udp", address = "192.0.2.1" }];
        object WithProxy(string username, string? password) =>
            Body(
                one,
                proxy: new
                {
                    type = "socks5",
                    address = "proxy.test",
                    port = 1080,
                    username,
                    password,
                    bypass = new[] { "192.168.0.0/16", "home.test" },
                }
            );

        V1Reply saved = await SettingsCalls.PutAsync(web, Section, WithProxy("porter", "proxy-test-secret"));
        saved.Expect(HttpStatusCode.OK);
        JsonElement proxy = saved.Json.GetProperty("proxy");
        Assert.Equal("socks5", proxy.GetProperty("type").GetString());
        Assert.Equal(1080, proxy.GetProperty("port").GetInt32());
        Assert.True(proxy.GetProperty("passwordSet").GetBoolean());
        Assert.DoesNotContain("proxy-test-secret", saved.Json.GetRawText(), StringComparison.Ordinal);
        Assert.Equal(
            ["192.168.0.0/16", "home.test"],
            proxy.GetProperty("bypass").EnumerateArray().Select(static item => item.GetString())
        );

        (await SettingsCalls.PutAsync(web, Section, WithProxy("porter", null))).Expect(HttpStatusCode.OK);
        Assert.Equal("proxy-test-secret", web.DnsServer.Proxy.Credential.Password);

        // The password belonged to the old account, so a new one starts with none.
        JsonElement other = (await SettingsCalls.PutAsync(web, Section, WithProxy("someone-else", null)))
            .Expect(HttpStatusCode.OK).Json;
        Assert.False(other.GetProperty("proxy").GetProperty("passwordSet").GetBoolean());
        Assert.Equal("", web.DnsServer.Proxy.Credential.Password);

        await web.RestartAsync();
        Assert.Equal("someone-else", web.DnsServer.Proxy.Credential.UserName);

        (await SettingsCalls.PutAsync(web, Section, Body(one, proxy: new { type = "none" }))).Expect(HttpStatusCode.OK);
        Assert.Null(web.DnsServer.Proxy);
    }

    /// <summary>
    /// A forwarder that stops answering is shown as down with why, and the console is told once. When it answers
    /// again it is shown as up, keeping when it last failed, and the console is told again.
    /// </summary>
    [Fact]
    public async Task Health_SaysWhichForwardersAnswer_AndTellsTheConsoleWhenOneChanges()
    {
        ConcurrentDictionary<string, string> failing = new();
        await using WebServiceHarness web = await WebServiceHarness.StartAsync(
            forwarderProbe: (forwarder, _) =>
                failing.TryGetValue(forwarder.OriginalAddress, out string? why)
                    ? Task.FromException(new TimeoutException(why))
                    : Task.CompletedTask
        );
        string admin = await web.AdminSessionAsync();
        ForwarderHealth health = ((IApiHost)web.WebService).ForwarderHealth;
        object[] two =
        [
            new { protocol = "udp", address = "192.0.2.1" },
            new { protocol = "tcp", address = "192.0.2.2" },
        ];
        (await SettingsCalls.PutAsync(web, Section, Body(two))).Expect(HttpStatusCode.OK);
        await health.CheckAsync(TestContext.Current.CancellationToken);

        Assert.Equal(["udp 192.0.2.1 up", "tcp 192.0.2.2 up"], await StatusesAsync(web));

        await using EventStream stream = await EventStream.OpenAsync(web, admin);
        failing["192.0.2.2"] = "No answer in time.";
        await health.CheckAsync(TestContext.Current.CancellationToken);
        await health.CheckAsync(TestContext.Current.CancellationToken);

        JsonElement down = (await HealthAsync(web))[1];
        Assert.Equal("down", down.GetProperty("status").GetString());
        Assert.Equal("No answer in time.", down.GetProperty("lastError").GetString());
        Assert.Equal(JsonValueKind.Null, down.GetProperty("latencyMs").ValueKind);
        Assert.NotEqual(JsonValueKind.Null, down.GetProperty("lastFailureAt").ValueKind);

        (string name, string data) = await stream.NextEventAsync();
        Assert.Equal("notice", name);
        Assert.Contains("192.0.2.2 stopped answering", data, StringComparison.Ordinal);
        Assert.Contains("warning", data, StringComparison.Ordinal);

        failing.Clear();
        await health.CheckAsync(TestContext.Current.CancellationToken);
        JsonElement back = (await HealthAsync(web))[1];
        Assert.Equal("up", back.GetProperty("status").GetString());
        Assert.NotEqual(JsonValueKind.Null, back.GetProperty("lastFailureAt").ValueKind);
        Assert.NotEqual(JsonValueKind.Null, back.GetProperty("latencyMs").ValueKind);

        // Only one notice came for the two failed checks, so the next is the recovery.
        (string _, string recovered) = await stream.NextEventAsync();
        Assert.Contains("192.0.2.2 is answering again", recovered, StringComparison.Ordinal);

        // A forwarder taken off the list is forgotten, and a new one starts untested.
        object[] other = [new { protocol = "udp", address = "192.0.2.9" }];
        (await SettingsCalls.PutAsync(web, Section, Body(other, resolveFromRoot: true))).Expect(HttpStatusCode.OK);
        await health.CheckAsync(TestContext.Current.CancellationToken);
        Assert.Equal(["udp 192.0.2.9 up"], await StatusesAsync(web));
    }

    [Fact]
    public async Task ANewForwarder_IsUntestedUntilItsFirstCheck_AndAFirstFailureIsNews()
    {
        List<NameServerAddress> listed = [NameServerAddress.Parse("192.0.2.1")];
        bool fails = true;
        await using ForwarderHealth health = new(
            () => listed,
            (_, _) => fails ? Task.FromException(new InvalidOperationException("Refused.")) : Task.CompletedTask,
            new ManualTime(ManualTime.WholeMillisecondNow())
        );
        List<ForwarderHealthView> changes = [];
        health.Changed += changes.Add;

        Assert.Equal(ForwarderStatus.Untested, Assert.Single(health.Views()).Status);

        await health.CheckAsync(TestContext.Current.CancellationToken);
        Assert.Equal(ForwarderStatus.Down, Assert.Single(changes).Status);

        fails = false;
        listed.Add(NameServerAddress.Parse("192.0.2.2"));
        await health.CheckAsync(TestContext.Current.CancellationToken);

        // The first came back, which is news. The second passed its first check, which isn't.
        Assert.Equal(2, changes.Count);
        Assert.Equal("192.0.2.1", changes[1].Forwarder.OriginalAddress);
        Assert.All(health.Views(), static view => Assert.Equal(ForwarderStatus.Up, view.Status));
    }

    [Fact]
    public async Task Presets_NameWellKnownResolvers_WithAddressesTheSettingsTake()
    {
        await using WebServiceHarness web = await WebServiceHarness.StartAsync();
        string admin = await web.AdminSessionAsync();

        JsonElement presets = (await web.V1Async(HttpMethod.Get, "settings/forwarders/presets", session: admin))
            .Expect(HttpStatusCode.OK).Json.GetProperty("items");

        Assert.Equal(
            ["Cloudflare", "Quad9", "Google", "AdGuard DNS"],
            presets.EnumerateArray().Select(static preset => preset.GetProperty("name").GetString())
        );

        (string Field, DnsTransportProtocol Protocol)[] protocols =
        [
            ("udp", DnsTransportProtocol.Udp),
            ("tls", DnsTransportProtocol.Tls),
            ("https", DnsTransportProtocol.Https),
            ("quic", DnsTransportProtocol.Quic),
        ];
        foreach (JsonElement preset in presets.EnumerateArray())
        {
            Assert.NotEqual(0, preset.GetProperty("udp").GetArrayLength());
            foreach ((string field, DnsTransportProtocol protocol) in protocols)
            {
                foreach (JsonElement address in preset.GetProperty(field).EnumerateArray())
                {
                    string text = address.GetString() ?? "";
                    Assert.True(ApiNameServer.TryParse(text, protocol, out _), text);
                }
            }
        }

        (_, string viewer) = await web.CreateApiTokenAsync(
            admin,
            new { settings = WebServiceHarness.Flags(view: true) },
            "forwarder viewer"
        );
        (await web.V1WithTokenAsync(HttpMethod.Get, "settings/forwarders/health", viewer)).Expect(HttpStatusCode.OK);
        (await web.V1WithTokenAsync(HttpMethod.Put, "settings/forwarders", viewer, Body([], resolveFromRoot: true)))
            .Expect(HttpStatusCode.Forbidden, "forbidden");
    }

    private static object Body(
        object[] forwarders,
        bool resolveFromRoot = false,
        int retries = 3,
        int timeoutMs = 2000,
        int concurrency = 4,
        object? proxy = null
    ) =>
        new { forwarders, resolveFromRoot, retries, timeoutMs, concurrency, proxy = proxy ?? new { type = "none" } };

    private static string[] Listed(JsonElement settings) =>
        [
            .. settings.GetProperty("forwarders").EnumerateArray().Select(
                static item => item.GetProperty("protocol").GetString() + " " + item.GetProperty("address").GetString()
            ),
        ];

    private static async Task<JsonElement> HealthAsync(WebServiceHarness web) =>
        (await web.V1Async(HttpMethod.Get, "settings/forwarders/health", session: await web.AdminSessionAsync()))
            .Expect(HttpStatusCode.OK).Json.GetProperty("items");

    private static async Task<string[]> StatusesAsync(WebServiceHarness web) =>
        [
            .. (await HealthAsync(web)).EnumerateArray().Select(
                static item => item.GetProperty("protocol").GetString() + " " + item.GetProperty("address").GetString()
                    + " " + item.GetProperty("status").GetString()
            ),
        ];
}
