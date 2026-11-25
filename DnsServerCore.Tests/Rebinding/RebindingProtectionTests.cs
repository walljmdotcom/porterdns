using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using DnsServerCore.Api;
using DnsServerCore.ApplicationCommon;
using DnsServerCore.Data;
using DnsServerCore.Rebinding;
using DnsServerCore.Tests.Api;
using DnsServerCore.Tests.Auth;
using TechnitiumLibrary.Net;
using TechnitiumLibrary.Net.Dns;
using TechnitiumLibrary.Net.Dns.ResourceRecords;
using Xunit;

namespace DnsServerCore.Tests.Rebinding;

/// <summary>
/// Rebinding protection as upstream's app did it, now in the core: which records an answer loses, which answers are
/// left alone, where the settings are kept, the one import of the app's config, and the settings endpoint.
/// </summary>
public sealed class RebindingProtectionTests
{
    private static readonly IPEndPoint Client = new(IPAddress.Parse("192.168.1.50"), 5353);

    [Fact]
    public async Task AResolvedAnswer_LosesTheRecordsThatPointInward_AndKeepsTheRest()
    {
        using ConfigFolder folder = new();
        RebindingProtection protection = await OpenAsync(folder, enabled: true);

        DnsDatagram mixed = Answer(
            false,
            A("evil.example", "203.0.113.5"),
            A("evil.example", "192.168.1.1"),
            Aaaa("evil.example", "fd00::1"),
            A("evil.example", "10.1.2.3"),
            A("evil.example", "198.51.100.7"),
            new DnsResourceRecord(
                "evil.example",
                DnsResourceRecordType.TXT,
                DnsClass.IN,
                60,
                new DnsTXTRecordData("192.168.1.1")
            )
        );

        DnsDatagram filtered = protection.Filter(Client, mixed);

        Assert.Equal(
            ["203.0.113.5", "198.51.100.7", "TXT"],
            filtered.Answer.Select(
                static record => record.RDATA is DnsARecordData a ? a.Address.ToString() : record.Type.ToString()
            )
        );
        Assert.Equal(mixed.RCODE, filtered.RCODE);
        Assert.Equal(mixed.Identifier, filtered.Identifier);

        // An answer with nothing pointing inward comes back as the same object, untouched.
        DnsDatagram clean = Answer(false, A("fine.example", "203.0.113.5"));
        Assert.Same(clean, protection.Filter(Client, clean));

        // An answer that was all inward keeps no records.
        Assert.Empty(protection.Filter(Client, Answer(false, A("evil.example", "127.0.0.1"))).Answer);
    }

    [Fact]
    public async Task PrivateDomains_OwnZones_BlockedAnswers_AndBypassedClients_AreLeftAlone()
    {
        using ConfigFolder folder = new();
        RebindingProtection protection = await OpenAsync(folder, enabled: true);
        await protection.SetAsync(
            protection.Settings with
            {
                PrivateDomains = ["Home.Arpa.", "plex.direct"],
                BypassNetworks = [NetworkAddress.Parse("192.168.9.0/24")],
            },
            TestContext.Current.CancellationToken
        );

        DnsDatagram home = Answer(false, A("NAS.home.arpa", "192.168.1.9"));
        Assert.Same(home, protection.Filter(Client, home));

        DnsDatagram deep = Answer(false, A("192-168-1-9.abc.plex.direct", "192.168.1.9"));
        Assert.Same(deep, protection.Filter(Client, deep));

        // A name that only ends like a private domain isn't under it.
        Assert.Empty(protection.Filter(Client, Answer(false, A("notplex.direct", "192.168.1.9"))).Answer);
        Assert.Empty(protection.Filter(Client, Answer(false, A("arpa", "192.168.1.9"))).Answer);

        DnsDatagram ownZone = Answer(true, A("printer.example", "192.168.1.20"));
        Assert.Same(ownZone, protection.Filter(Client, ownZone));

        DnsDatagram blocked = Answer(false, A("ads.example", "127.0.0.1"));
        blocked.Tag = DnsServerResponseType.Blocked;
        Assert.Same(blocked, protection.Filter(Client, blocked));

        DnsDatagram inward = Answer(false, A("evil.example", "192.168.1.1"));
        Assert.Same(inward, protection.Filter(new IPEndPoint(IPAddress.Parse("192.168.9.4"), 53), inward));
        Assert.Empty(protection.Filter(Client, inward).Answer);

        await protection.SetAsync(
            protection.Settings with { Enabled = false },
            TestContext.Current.CancellationToken
        );
        Assert.Same(inward, protection.Filter(Client, inward));
    }

    /// <summary>
    /// A new server has protection off, with the private ranges ready. What is set is stored, and read again by the
    /// next start.
    /// </summary>
    [Fact]
    public async Task Settings_StartOffWithThePrivateRanges_AndAreStored()
    {
        using ConfigFolder folder = new();
        RebindingProtection first = await OpenAsync(folder);

        Assert.False(first.Settings.Enabled);
        Assert.Equal(
            ["10.0.0.0/8", "127.0.0.0/8", "169.254.0.0/16", "172.16.0.0/12", "192.168.0.0/16", "fc00::/7", "fe80::/10"],
            first.Settings.PrivateNetworks.Select(static network => network.ToString()).Order(StringComparer.Ordinal)
        );
        Assert.Equal(["home.arpa"], first.Settings.PrivateDomains);
        Assert.Empty(first.Settings.BypassNetworks);

        await first.SetAsync(
            new RebindingSettings(
                true,
                [NetworkAddress.Parse("10.0.0.0/8")],
                ["lan.test", "LAN.test", "other.test"],
                [NetworkAddress.Parse("10.9.9.9")]
            ),
            TestContext.Current.CancellationToken
        );

        RebindingProtection second = await OpenAsync(folder);
        Assert.True(second.Settings.Enabled);
        Assert.Equal(["10.0.0.0/8"], second.Settings.PrivateNetworks.Select(static network => network.ToString()));
        Assert.Equal(["lan.test", "other.test"], second.Settings.PrivateDomains);
        Assert.Equal(["10.9.9.9"], second.Settings.BypassNetworks.Select(static network => network.ToString()));
    }

    /// <summary>
    /// The first start takes the app's settings, whatever its folder is called and whatever other apps sit beside
    /// it. Later starts never read the file again, and a config that can't be read fails the start.
    /// </summary>
    [Fact]
    public async Task TheAppsSettings_AreImportedOnce()
    {
        using ConfigFolder folder = new();
        WriteApp(folder, "Other", "not json");
        WriteApp(folder, "Blocking", """{ "networkGroupMap": {}, "groups": [] }""");
        WriteApp(
            folder,
            "My Rebinding",
            """
            {
              // The app's config may hold comments.
              "enableProtection": true,
              "privateNetworks": ["192.168.0.0/16", "fd00::/8"],
              "privateDomains": ["home.arpa", "corp.test"]
            }
            """
        );

        RebindingProtection first = await OpenAsync(folder);
        Assert.True(first.Settings.Enabled);
        Assert.Equal(
            ["192.168.0.0/16", "fd00::/8"],
            first.Settings.PrivateNetworks.Select(static network => network.ToString()).Order(StringComparer.Ordinal)
        );
        Assert.Equal(["home.arpa", "corp.test"], first.Settings.PrivateDomains);
        Assert.Empty(first.Settings.BypassNetworks);

        const string off = """{ "enableProtection": false, "privateNetworks": [], "privateDomains": [] }""";
        WriteApp(folder, "My Rebinding", off);
        RebindingProtection second = await OpenAsync(folder);
        Assert.True(second.Settings.Enabled);

        using ConfigFolder broken = new();
        WriteApp(broken, "Rebinding", """{ "privateNetworks": ["not a network"], "privateDomains": [] }""");
        InvalidDataException ex = await Assert.ThrowsAsync<InvalidDataException>(() => OpenAsync(broken));
        Assert.Contains("dnsApp.config", ex.Message, StringComparison.Ordinal);

        // A folder with no such app keeps the defaults, and stops looking.
        using ConfigFolder none = new();
        Assert.False((await OpenAsync(none)).Settings.Enabled);
        const string late = """{ "enableProtection": true, "privateNetworks": ["10.0.0.0/8"], "privateDomains": [] }""";
        WriteApp(none, "Late", late);
        Assert.False((await OpenAsync(none)).Settings.Enabled);
    }

    /// <summary>
    /// With no app config to import, a new server starts protected and an imported upstream config, which had no
    /// protection, starts unprotected. The app's own config wins either way, and only the first start decides.
    /// </summary>
    [Theory]
    [InlineData(true, null, true)]
    [InlineData(false, null, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, true)]
    public async Task TheFirstStart_PicksTheDefault_ByWhetherTheServerIsNew(bool newServer, bool? app, bool expected)
    {
        using ConfigFolder folder = new();
        if (app is bool on)
        {
            string config = $$"""
                { "enableProtection": {{(on ? "true" : "false")}}, "privateNetworks": [], "privateDomains": [] }
                """;
            WriteApp(folder, "Rebinding", config);
        }

        Assert.Equal(expected, (await OpenAsync(folder, newServer: newServer)).Settings.Enabled);
        Assert.Equal(expected, (await OpenAsync(folder, newServer: !newServer)).Settings.Enabled);
    }

    /// <summary>
    /// The endpoint's settings are the ones the DNS server filters by, a bad list is refused whole, and changing
    /// them needs settings: modify.
    /// </summary>
    [Fact]
    public async Task TheSettingsEndpoint_TurnsProtectionOn_ChecksWhatItIsGiven_AndNeedsSettings()
    {
        await using WebServiceHarness web = await WebServiceHarness.StartAsync();
        string admin = await web.AdminSessionAsync();

        JsonElement before = await SettingsCalls.GetAsync(web, "rebinding");
        Assert.False(before.GetProperty("enabled").GetBoolean());
        Assert.Equal(7, before.GetProperty("privateNetworks").GetArrayLength());

        Dictionary<string, object?> body = SettingsCalls.Editable(before);
        body["enabled"] = true;
        body["privateDomains"] = new[] { " Home.Arpa. ", "plex.direct" };
        body["bypassNetworks"] = new[] { "192.168.1.5" };
        JsonElement saved = (await SettingsCalls.PutAsync(web, "rebinding", body)).Expect(HttpStatusCode.OK).Json;
        Assert.True(saved.GetProperty("enabled").GetBoolean());
        Assert.Equal(
            ["home.arpa", "plex.direct"],
            saved.GetProperty("privateDomains").EnumerateArray().Select(static item => item.GetString())
        );

        // What the endpoint saved is what the server's own filter goes by.
        RebindingProtection protection = ((IApiHost)web.WebService).Rebinding;
        Assert.Same(protection, web.DnsServer.Rebinding);
        Assert.Empty(protection.Filter(Client, Answer(false, A("evil.example", "10.0.0.1"))).Answer);

        body["privateNetworks"] = new[] { "10.0.0.0/8", "nonsense" };
        body["privateDomains"] = new[] { "bad..name" };
        body["bypassNetworks"] = null;
        V1Reply refused = await SettingsCalls.PutAsync(web, "rebinding", body);
        refused.Expect(HttpStatusCode.UnprocessableEntity, "validation-failed");
        JsonElement errors = refused.Json.GetProperty("errors");
        foreach (string field in (string[])["privateNetworks", "privateDomains", "bypassNetworks"])
            Assert.True(errors.TryGetProperty(field, out _), field);

        string[] none = [];
        V1Reply empty = await SettingsCalls.PutAsync(
            web,
            "rebinding",
            new { enabled = true, privateNetworks = none, privateDomains = none, bypassNetworks = none }
        );
        empty.Expect(HttpStatusCode.UnprocessableEntity, "validation-failed");
        Assert.True(protection.Settings.Enabled);
        Assert.Equal(7, protection.Settings.PrivateNetworks.Count);

        (_, string viewer) = await web.CreateApiTokenAsync(
            admin,
            new { settings = WebServiceHarness.Flags(view: true) },
            "settings viewer"
        );
        (await web.V1WithTokenAsync(HttpMethod.Get, "settings/rebinding", viewer)).Expect(HttpStatusCode.OK);
        (await web.V1WithTokenAsync(HttpMethod.Put, "settings/rebinding", viewer, body))
            .Expect(HttpStatusCode.Forbidden, "forbidden");
    }

    private static async Task<RebindingProtection> OpenAsync(
        ConfigFolder folder,
        bool enabled = false,
        bool newServer = false
    )
    {
        DataStore data = await DataStore.OpenAsync(folder.Path, TestContext.Current.CancellationToken);
        LogManager log = new(false, folder.Path);
        RebindingProtection protection = await RebindingProtection.OpenAsync(
            data.Porter,
            folder.Path,
            newServer,
            log,
            TestContext.Current.CancellationToken
        );

        if (enabled)
        {
            await protection.SetAsync(
                protection.Settings with { Enabled = true },
                TestContext.Current.CancellationToken
            );
        }

        return protection;
    }

    private static void WriteApp(ConfigFolder folder, string app, string config)
    {
        string path = folder.PathOf("apps/" + app);
        Directory.CreateDirectory(path);
        File.WriteAllText(Path.Combine(path, "dnsApp.config"), config);
    }

    private static DnsResourceRecord A(string name, string address) =>
        new(name, DnsResourceRecordType.A, DnsClass.IN, 60, new DnsARecordData(IPAddress.Parse(address)));

    private static DnsResourceRecord Aaaa(string name, string address) =>
        new(name, DnsResourceRecordType.AAAA, DnsClass.IN, 60, new DnsAAAARecordData(IPAddress.Parse(address)));

    private static DnsDatagram Answer(bool authoritative, params DnsResourceRecord[] records)
    {
        DnsQuestionRecord[] question = [new(records[0].Name, DnsResourceRecordType.A, DnsClass.IN)];
        return new DnsDatagram(
            77,
            true,
            DnsOpcode.StandardQuery,
            authoritative,
            false,
            true,
            true,
            false,
            false,
            DnsResponseCode.NoError,
            question,
            records
        );
    }
}
