using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using DnsServerCore.Api;
using DnsServerCore.Data;
using DnsServerCore.Forwarding;
using DnsServerCore.Tests.Api;
using DnsServerCore.Tests.Auth;
using DnsServerCore.Tests.EndToEnd;
using TechnitiumLibrary.Net;
using TechnitiumLibrary.Net.Dns;
using TechnitiumLibrary.Net.Dns.ResourceRecords;
using Xunit;

namespace DnsServerCore.Tests.Forwarding;

/// <summary>
/// Forwarding by rule, as upstream's Advanced Forwarding app did it, now in the core: which rule a name and a
/// client get, what a rule's answer holds, where rules are kept, the one import of the app's config, a query
/// reaching the rule's forwarder, and the endpoint.
/// </summary>
public sealed class ForwardingRulesTests
{
    private static readonly IPEndPoint Anyone = new(IPAddress.Parse("203.0.113.9"), 5353);

    [Fact]
    public async Task TheLongestMatchingDomainWins_AndAWildcardCoversOnlyTheNamesUnderIt()
    {
        using ConfigFolder folder = new();
        ForwardingRules rules = await OpenAsync(
            folder,
            static name => name.EndsWith(".home.arpa", StringComparison.Ordinal)
        );
        await rules.SetAsync(
            [
                Rule(["example.com"], "192.0.2.1"),
                Rule(["*"], "192.0.2.2"),
                Rule(["*.corp.example.com"], "192.0.2.3"),
                Rule(["Deep.Corp.Example.com"], "192.0.2.4"),
            ],
            TestContext.Current.CancellationToken
        );

        Assert.Equal("192.0.2.1", To(rules, "WWW.Example.com"));
        Assert.Equal("192.0.2.1", To(rules, "example.com"));
        Assert.Equal("192.0.2.3", To(rules, "x.corp.example.com"));
        Assert.Equal("192.0.2.1", To(rules, "corp.example.com"));
        Assert.Equal("192.0.2.4", To(rules, "deep.corp.example.com"));
        Assert.Equal("192.0.2.4", To(rules, "a.deep.corp.example.com"));
        Assert.Equal("192.0.2.2", To(rules, "elsewhere.test"));

        // Every name doesn't take in the names the server serves itself, and a listed name still does.
        Assert.Null(To(rules, "nas.home.arpa"));

        // A query that doesn't ask for recursion is never forwarded.
        Assert.Null(rules.Answer(Request("www.example.com", recursionDesired: false), Anyone));
    }

    [Fact]
    public async Task ARulesAnswer_HoldsItsForwardersAsRecords_AndNothingElse()
    {
        using ConfigFolder folder = new();
        ForwardingRules rules = await OpenAsync(folder);
        await rules.SetAsync(
            [
                new ForwardingRule(
                    0,
                    true,
                    ["example.com"],
                    [],
                    [
                        new RuleForwarder(DnsTransportProtocol.Tls, "dns.example (192.0.2.1:853)", true),
                        new RuleForwarder(DnsTransportProtocol.Udp, "192.0.2.2", false),
                    ]
                ),
            ],
            TestContext.Current.CancellationToken
        );

        DnsDatagram request = Request("Www.Example.com");
        DnsDatagram answer = Assert.IsType<DnsDatagram>(rules.Answer(request, Anyone));

        Assert.Equal(DnsResponseCode.NoError, answer.RCODE);
        Assert.Equal(request.Identifier, answer.Identifier);
        Assert.False(answer.AuthoritativeAnswer);
        Assert.Empty(answer.Answer);
        Assert.Equal(2, answer.Authority.Count);
        Assert.All(
            answer.Authority,
            static record =>
            {
                Assert.Equal(DnsResourceRecordType.FWD, record.Type);
                Assert.Equal("Www.Example.com", record.Name);
            }
        );
        DnsForwarderRecordData first = Assert.IsType<DnsForwarderRecordData>(answer.Authority[0].RDATA);
        Assert.Equal(DnsTransportProtocol.Tls, first.Protocol);
        Assert.Equal("dns.example (192.0.2.1:853)", first.Forwarder);
        Assert.True(first.DnssecValidation);
        Assert.Equal(DnsForwarderRecordProxyType.DefaultProxy, first.ProxyType);
        Assert.False(Assert.IsType<DnsForwarderRecordData>(answer.Authority[1].RDATA).DnssecValidation);
    }

    /// <summary>
    /// The narrowest network that holds a client picks its rules, and those replace the rules for everyone: a name
    /// only the wider rules list isn't forwarded for that client. A rule turned off is as if it weren't there.
    /// </summary>
    [Fact]
    public async Task AClientsNarrowestNetwork_PicksItsRules_InPlaceOfTheWiderOnes()
    {
        using ConfigFolder folder = new();
        ForwardingRules rules = await OpenAsync(folder);
        ForwardingRule everyone = Rule(["example.com", "other.com"], "192.0.2.1");
        ForwardingRule lan = Rule(["example.com"], "192.0.2.5") with
        {
            Networks = [NetworkAddress.Parse("192.168.0.0/16")],
        };
        ForwardingRule kids = Rule(["*"], "192.0.2.7") with
        {
            Networks = [NetworkAddress.Parse("192.168.5.0/24"), NetworkAddress.Parse("fd00:5::/64")],
        };
        await rules.SetAsync([everyone, lan, kids], TestContext.Current.CancellationToken);

        Assert.Equal("192.0.2.1", To(rules, "example.com", "203.0.113.9"));
        Assert.Equal("192.0.2.1", To(rules, "other.com", "2001:db8::1"));

        Assert.Equal("192.0.2.5", To(rules, "example.com", "192.168.9.9"));
        Assert.Null(To(rules, "other.com", "192.168.9.9"));

        Assert.Equal("192.0.2.7", To(rules, "example.com", "192.168.5.9"));
        Assert.Equal("192.0.2.7", To(rules, "anything.test", "fd00:5::9"));
        Assert.Equal("192.0.2.7", To(rules, "anything.test", "::ffff:192.168.5.9"));

        await rules.SetAsync(
            [everyone, lan, kids with { Enabled = false }],
            TestContext.Current.CancellationToken
        );
        Assert.Equal("192.0.2.5", To(rules, "example.com", "192.168.5.9"));
        Assert.Null(To(rules, "anything.test", "192.168.5.9"));
    }

    [Fact]
    public async Task Rules_AreStoredInOrder_AndReadByTheNextStart()
    {
        using ConfigFolder folder = new();
        ForwardingRules first = await OpenAsync(folder);
        Assert.Empty(first.Rules);

        await first.SetAsync(
            [
                Rule(["b.test", "A.test", "a.test"], "192.0.2.2") with { Enabled = false },
                new ForwardingRule(
                    99,
                    true,
                    ["*"],
                    [NetworkAddress.Parse("10.0.0.0/8")],
                    [new RuleForwarder(DnsTransportProtocol.Https, "https://dns.example/dns-query (192.0.2.3)", true)]
                ),
            ],
            TestContext.Current.CancellationToken
        );

        ForwardingRules second = await OpenAsync(folder);
        Assert.Equal([1L, 2L], second.Rules.Select(static rule => rule.Id));
        Assert.False(second.Rules[0].Enabled);
        Assert.Equal(["b.test", "a.test"], second.Rules[0].Domains);
        Assert.Equal(["10.0.0.0/8"], second.Rules[1].Networks.Select(static network => network.ToString()));
        Assert.Equal(
            new RuleForwarder(DnsTransportProtocol.Https, "https://dns.example/dns-query (192.0.2.3)", true),
            Assert.Single(second.Rules[1].Forwarders)
        );
        Assert.Equal("https://dns.example/dns-query (192.0.2.3)", To(second, "x.test", "10.1.1.1"));
    }

    /// <summary>
    /// The first start turns each of a group's forwardings into a rule for the networks mapped to that group. What
    /// the app had that Porter doesn't is left behind. Later starts never read the file again.
    /// </summary>
    [Fact]
    public async Task TheAppsConfig_IsImportedOnce_AsARulePerForwarding()
    {
        using ConfigFolder folder = new();
        WriteApp(folder, "Other", "not json");
        WriteApp(folder, "Blocking", """{ "networkGroupMap": {}, "groups": [] }""");
        WriteApp(
            folder,
            "Advanced Forwarding",
            """
            {
              "enableForwarding": true,
              "proxyServers": [
                { "name": "local-proxy", "type": "socks5", "proxyAddress": "localhost", "proxyPort": 1080 }
              ],
              "forwarders": [
                { "name": "quad9-doh", "proxy": null, "dnssecValidation": true, "forwarderProtocol": "Https",
                  "forwarderAddresses": ["https://dns.quad9.net/dns-query (9.9.9.9)"] },
                { "name": "two", "dnssecValidation": false, "forwarderProtocol": "Tls",
                  "forwarderAddresses": ["1.1.1.1", "8.8.8.8"] },
                { "name": "proxied", "proxy": "local-proxy", "dnssecValidation": true, "forwarderProtocol": "Udp",
                  "forwarderAddresses": ["9.9.9.9"] }
              ],
              "networkGroupMap": { "0.0.0.0/0": "everyone", "[::]/0": "everyone", "192.168.5.0/24": "kids" },
              "groups": [
                { "name": "everyone", "enableForwarding": true,
                  "forwardings": [
                    { "forwarders": ["quad9-doh"], "domains": ["Example.com"] },
                    { "forwarders": ["two", "proxied"], "domains": ["*"] }
                  ],
                  "adguardUpstreams": [{ "configFile": "adguard-upstreams.txt" }] },
                { "name": "kids", "enableForwarding": false,
                  "forwardings": [{ "forwarders": ["two"], "domains": ["*.school.test", "not a name!"] }] },
                { "name": "unused", "forwardings": [{ "forwarders": ["two"], "domains": ["x.test"] }] }
              ]
            }
            """
        );

        ForwardingRules first = await OpenAsync(folder);

        Assert.Equal(3, first.Rules.Count);
        ForwardingRule example = first.Rules[0];
        Assert.True(example.Enabled);
        Assert.Equal(["example.com"], example.Domains);
        Assert.Empty(example.Networks);
        Assert.Equal(
            [new RuleForwarder(DnsTransportProtocol.Https, "https://dns.quad9.net/dns-query (9.9.9.9)", true)],
            example.Forwarders
        );

        Assert.Equal(["*"], first.Rules[1].Domains);
        Assert.Equal(
            ["Tls 1.1.1.1 False", "Tls 8.8.8.8 False", "Udp 9.9.9.9 True"],
            first.Rules[1].Forwarders.Select(static f => f.Protocol + " " + f.Address + " " + f.DnssecValidation)
        );

        ForwardingRule kids = first.Rules[2];
        Assert.False(kids.Enabled);
        Assert.Equal(["*.school.test"], kids.Domains);
        Assert.Equal(["192.168.5.0/24"], kids.Networks.Select(static network => network.ToString()));

        string log = await LogOfAsync(folder);
        Assert.Contains("imported 3 rules", log, StringComparison.Ordinal);
        Assert.Contains("'proxied' went through the app's proxy 'local-proxy'", log, StringComparison.Ordinal);
        Assert.Contains(
            "'everyone' sent every name elsewhere before it read the AdGuard upstreams file 'adguard-upstreams.txt'",
            log,
            StringComparison.Ordinal
        );
        Assert.Contains("'unused' had no network mapped", log, StringComparison.Ordinal);

        WriteApp(folder, "Advanced Forwarding", """{ "forwarders": [], "networkGroupMap": {}, "groups": [] }""");
        Assert.Equal(3, (await OpenAsync(folder)).Rules.Count);

        using ConfigFolder broken = new();
        WriteApp(
            broken,
            "Forwarding",
            """
            { "forwarders": [], "networkGroupMap": { "0.0.0.0/0": "g" },
              "groups": [{ "name": "g", "forwardings": [{ "forwarders": ["missing"], "domains": ["x.test"] }] }] }
            """
        );
        InvalidDataException ex = await Assert.ThrowsAsync<InvalidDataException>(() => OpenAsync(broken));
        Assert.Contains("'missing' isn't defined", ex.Message, StringComparison.Ordinal);

        // With the app turned off as a whole, its rules come in turned off.
        using ConfigFolder off = new();
        WriteApp(
            off,
            "Forwarding",
            """
            { "enableForwarding": false,
              "forwarders": [{ "name": "f", "forwarderProtocol": "Udp", "forwarderAddresses": ["192.0.2.1"] }],
              "networkGroupMap": { "0.0.0.0/0": "g" },
              "groups": [{ "name": "g", "forwardings": [{ "forwarders": ["f"], "domains": ["x.test"] }] }] }
            """
        );
        Assert.False(Assert.Single((await OpenAsync(off)).Rules).Enabled);
    }

    /// <summary>
    /// A group's AdGuard upstreams files become rules for the group, sending each name where the app sent it: the
    /// group's forwardings first, then each file's named domains, then its default upstreams, with <c>#</c> sending
    /// names to the defaults. What the app never reached, and files it couldn't read, are logged and left behind.
    /// </summary>
    [Fact]
    public async Task TheAppsAdGuardFiles_AreImported_AsTheAppReachedThem()
    {
        using ConfigFolder folder = new();
        WriteApp(
            folder,
            "Advanced Forwarding",
            """
            { "forwarders": [{ "name": "f", "forwarderProtocol": "Udp", "forwarderAddresses": ["192.0.2.9"] }],
              "networkGroupMap": { "0.0.0.0/0": "everyone" },
              "groups": [{ "name": "everyone",
                "forwardings": [{ "forwarders": ["f"], "domains": ["example.com"] }],
                "adguardUpstreams": [
                  { "configFile": "upstreams.txt", "dnssecValidation": false },
                  { "configFile": "late.txt" }
                ] }] }
            """
        );
        WriteAppFile(
            folder,
            "Advanced Forwarding",
            "upstreams.txt",
            """
            # Comments and blank lines are skipped.

            192.0.2.1
            udp://192.0.2.2
            [/Host.test/other.test/]tls://192.0.2.3 https://dns.example/dns-query (192.0.2.4)
            [/maps.host.test/]#
            [/sub.example.com/]192.0.2.5
            [/home/]192.0.2.6
            """
        );
        WriteAppFile(folder, "Advanced Forwarding", "late.txt", "[/late.test/]192.0.2.7");

        ForwardingRules rules = await OpenAsync(folder);

        Assert.Equal(
            ["example.com", "host.test other.test", "maps.host.test", "home", "*"],
            rules.Rules.Select(static rule => string.Join(' ', rule.Domains))
        );
        Assert.Equal(
            ["Tls tls://192.0.2.3 False", "Https https://dns.example/dns-query (192.0.2.4) False"],
            rules.Rules[1].Forwarders.Select(static f => f.Protocol + " " + f.Address + " " + f.DnssecValidation)
        );
        Assert.Equal("192.0.2.9", To(rules, "www.example.com"));
        Assert.Equal("192.0.2.9", To(rules, "x.sub.example.com"));
        Assert.Equal("192.0.2.1", To(rules, "maps.host.test"));
        Assert.Equal("192.0.2.6", To(rules, "nas.home"));
        Assert.Equal("192.0.2.1", To(rules, "late.test"));
        Assert.Equal(
            ["Udp 192.0.2.1 False", "Udp udp://192.0.2.2 False"],
            rules.Rules[4].Forwarders.Select(static f => f.Protocol + " " + f.Address + " " + f.DnssecValidation)
        );

        string log = await LogOfAsync(folder);
        Assert.Contains("named 1 domains that the group's forwardings or an earlier file", log, StringComparison.Ordinal);
        Assert.Contains("before it read the AdGuard upstreams file 'late.txt'", log, StringComparison.Ordinal);

        // A file the app couldn't load, missing or malformed, imports nothing and doesn't stop the start.
        using ConfigFolder unread = new();
        WriteApp(
            unread,
            "Forwarding",
            """
            { "forwarders": [], "networkGroupMap": { "0.0.0.0/0": "g" },
              "groups": [{ "name": "g",
                "adguardUpstreams": [{ "configFile": "gone.txt" }, { "configFile": "bad.txt" }] }] }
            """
        );
        WriteAppFile(unread, "Forwarding", "bad.txt", "[/x.test/]#\n192.0.2.1");

        Assert.Empty((await OpenAsync(unread)).Rules);
        string unreadLog = await LogOfAsync(unread);
        Assert.Contains("file 'gone.txt', which isn't at", unreadLog, StringComparison.Ordinal);
        Assert.Contains("A '#' line comes before any default upstream.", unreadLog, StringComparison.Ordinal);
    }

    /// <summary>
    /// Through a running server: a name under a rule is asked of the rule's forwarder and not the server's own,
    /// and every other name still goes to the server's own.
    /// </summary>
    [Fact]
    public async Task AQueryForARulesName_GoesToTheRulesForwarder()
    {
        await using LoopbackServer server = await LoopbackServer.StartAsync();
        await using FakeUpstream ruled = new();
        ruled.AnswerEveryName("198.51.100.77", 0);
        server.Upstream.AnswerEveryName("198.51.100.11", 0);

        using ConfigFolder folder = new();
        ForwardingRules rules = await OpenAsync(folder);
        await rules.SetAsync(
            [Rule(["corp.example"], ruled.EndPoint.ToString())],
            TestContext.Current.CancellationToken
        );
        server.Server.ForwardingRules = rules;

        DnsDatagram inside = await server.QueryAsync("app.corp.example");
        DnsDatagram outside = await server.QueryAsync("www.other.example");

        Assert.Equal("198.51.100.77", Address(inside));
        Assert.Equal("198.51.100.11", Address(outside));
        Assert.Equal(1, ruled.TotalQueries);
        Assert.Equal(1, server.Upstream.TotalQueries);
    }

    [Fact]
    public async Task TheRulesEndpoint_ReplacesTheList_AndRefusesABadRuleFieldByField()
    {
        await using WebServiceHarness web = await WebServiceHarness.StartAsync();
        string admin = await web.AdminSessionAsync();
        const string path = "settings/forwarders/rules";

        JsonElement none = (await web.V1Async(HttpMethod.Get, path, session: admin)).Expect(HttpStatusCode.OK).Json;
        Assert.Empty(none.GetProperty("items").EnumerateArray());

        var body = new
        {
            items = new object[]
            {
                new
                {
                    domains = new[] { " Corp.Example. ", "*.lab.test" },
                    networks = new[] { "192.168.5.0/24" },
                    forwarders = new object[]
                    {
                        new { protocol = "tls", address = "dns.example (192.0.2.1:853)", dnssecValidation = true },
                        new { protocol = "udp", address = "192.0.2.2" },
                    },
                },
                new
                {
                    enabled = false,
                    domains = new[] { "*" },
                    forwarders = new object[] { new { protocol = "udp", address = "192.0.2.3" } },
                },
            },
        };
        JsonElement saved = (await web.V1Async(HttpMethod.Put, path, body, admin)).Expect(HttpStatusCode.OK).Json;
        JsonElement[] items = [.. saved.GetProperty("items").EnumerateArray()];
        Assert.Equal(1, items[0].GetProperty("id").GetInt64());
        Assert.True(items[0].GetProperty("enabled").GetBoolean());
        Assert.Equal(
            ["corp.example", "*.lab.test"],
            items[0].GetProperty("domains").EnumerateArray().Select(static d => d.GetString())
        );
        Assert.True(items[0].GetProperty("forwarders")[0].GetProperty("dnssecValidation").GetBoolean());
        Assert.False(items[0].GetProperty("forwarders")[1].GetProperty("dnssecValidation").GetBoolean());
        Assert.False(items[1].GetProperty("enabled").GetBoolean());
        Assert.Empty(items[1].GetProperty("networks").EnumerateArray());

        // The server asks the same rules the endpoint saved.
        ForwardingRules rules = ((IApiHost)web.WebService).ForwardingRules;
        Assert.Same(rules, web.DnsServer.ForwardingRules);
        Assert.Equal("dns.example (192.0.2.1:853)", To(rules, "x.corp.example", "192.168.5.9"));

        var bad = new
        {
            items = new object[]
            {
                new
                {
                    domains = new[] { "bad..name", "*." },
                    networks = new[] { "not a network" },
                    forwarders = new object[]
                    {
                        new { protocol = "smoke", address = "192.0.2.1" },
                        new { protocol = "udp", address = "!!" },
                    },
                },
                new { domains = Array.Empty<string>(), forwarders = Array.Empty<object>() },
            },
        };
        V1Reply refused = await web.V1Async(HttpMethod.Put, path, bad, admin);
        refused.Expect(HttpStatusCode.UnprocessableEntity, "validation-failed");
        JsonElement errors = refused.Json.GetProperty("errors");
        foreach (string field in (string[])
            [
                "items[0].domains", "items[0].networks", "items[0].forwarders[0].protocol",
                "items[0].forwarders[1].address", "items[1].domains", "items[1].forwarders",
            ])
        {
            Assert.True(errors.TryGetProperty(field, out _), field + " in " + errors.GetRawText());
        }

        Assert.Equal(2, rules.Rules.Count);

        (await web.V1Async(HttpMethod.Put, path, new { items = Array.Empty<object>() }, admin))
            .Expect(HttpStatusCode.OK);
        Assert.Empty(rules.Rules);
    }

    [Theory]
    [InlineData("example.com", true)]
    [InlineData("*.example.com", true)]
    [InlineData("*", true)]
    [InlineData("*.", false)]
    [InlineData("", false)]
    [InlineData("bad..name", false)]
    [InlineData("a.*.example.com", false)]
    public void ARulesDomain_IsAName_AWildcardUnderAName_OrEverything(string text, bool valid)
    {
        Assert.Equal(valid, ForwardingRules.IsDomain(text));
    }

    internal static ForwardingRule Rule(string[] domains, string forwarder) =>
        new(0, true, domains, [], [new RuleForwarder(DnsTransportProtocol.Udp, forwarder, false)]);

    /// <summary>The first forwarder of the rule a query gets, or null when no rule takes it.</summary>
    private static string? To(ForwardingRules rules, string name, string client = "203.0.113.9") =>
        rules.Answer(Request(name), new IPEndPoint(IPAddress.Parse(client), 5353)) is DnsDatagram answer
            ? Assert.IsType<DnsForwarderRecordData>(answer.Authority[0].RDATA).Forwarder
            : null;

    private static DnsDatagram Request(string name, bool recursionDesired = true) =>
        new(
            42,
            false,
            DnsOpcode.StandardQuery,
            false,
            false,
            recursionDesired,
            false,
            false,
            false,
            DnsResponseCode.NoError,
            [new DnsQuestionRecord(name, DnsResourceRecordType.A, DnsClass.IN)]
        );

    private static string Address(DnsDatagram response) =>
        Assert.IsType<DnsARecordData>(Assert.Single(response.Answer).RDATA).Address.ToString();

    internal static async Task<ForwardingRules> OpenAsync(ConfigFolder folder, Func<string, bool>? servedHere = null)
    {
        DataStore data = await DataStore.OpenAsync(folder.Path, TestContext.Current.CancellationToken);
        await using LogManager log = NewLog(folder);
        return await ForwardingRules.OpenAsync(
            data.Porter,
            folder.Path,
            log,
            servedHere ?? (static _ => false),
            TimeProvider.System,
            TestContext.Current.CancellationToken
        );
    }

    private static LogManager NewLog(ConfigFolder folder)
    {
        LogManager log = new(false, folder.Path);
        log.LoadSettings(log.CaptureSettings() with { LoggingType = (long)LoggingType.File, Folder = "logs" });
        return log;
    }

    /// <summary>Everything the folder's log files hold. Each open writes into the day's file, and closes it.
    /// </summary>
    private static async Task<string> LogOfAsync(ConfigFolder folder)
    {
        string text = "";
        foreach (string file in Directory.GetFiles(folder.PathOf("logs")))
            text += await File.ReadAllTextAsync(file, TestContext.Current.CancellationToken);

        return text;
    }

    private static void WriteApp(ConfigFolder folder, string app, string config) =>
        WriteAppFile(folder, app, "dnsApp.config", config);

    private static void WriteAppFile(ConfigFolder folder, string app, string file, string text)
    {
        string path = folder.PathOf("apps/" + app);
        Directory.CreateDirectory(path);
        File.WriteAllText(Path.Combine(path, file), text);
    }
}
