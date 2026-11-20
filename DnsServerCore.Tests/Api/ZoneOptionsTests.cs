using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using DnsServerCore.Auth;
using DnsServerCore.Dns.Zones;
using DnsServerCore.Tests.Auth;
using TechnitiumLibrary.Net;
using TechnitiumLibrary.Net.Dns;
using TechnitiumLibrary.Net.Dns.ResourceRecords;
using Xunit;
using static DnsServerCore.Tests.Api.ZoneCalls;

namespace DnsServerCore.Tests.Api;

/// <summary>/api/v1/zones/{name}/options: query access, zone transfer, notify, and dynamic updates.</summary>
public sealed class ZoneOptionsTests : IClassFixture<RunningWebService>
{
    private const string Secret = "c2VjcmV0LXNlY3JldC1zZWNyZXQtc2VjcmV0IQ==";

    private static readonly string[] None = [];

    private readonly WebServiceHarness _web;

    public ZoneOptionsTests(RunningWebService running)
    {
        _web = running.Harness;
        _web.DnsServer.TsigKeys = new Dictionary<string, TsigKey>
        {
            ["xfr-key"] = new("xfr-key", Secret, TsigAlgorithm.HMAC_SHA256),
            ["update-key"] = new("update-key", Secret, TsigAlgorithm.HMAC_SHA256),
        };
    }

    [Fact]
    public async Task ANewPrimary_HasTheDefaults_AndListsKeyNamesToAZoneViewerWithoutSecrets()
    {
        await CreatePrimaryAsync(_web, "options-defaults.test");
        await _web.CreateUserAsync("options-viewer");
        GrantZone(_web, "options-defaults.test", "options-viewer", PermissionFlag.View);
        string session = await _web.ConsoleSignInAsync("options-viewer");

        V1Reply reply = await _web.V1Async(HttpMethod.Get, "zones/options-defaults.test/options", session: session);

        AssertJson(
            """
            {
              "queryAccess": { "mode": "anyone", "networks": [] },
              "transfer": { "mode": "zoneNameServers", "networks": [], "tsigKeys": [] },
              "notify": { "mode": "zoneNameServers", "servers": [] },
              "updates": { "mode": "nobody", "networks": [], "policies": [] },
              "primary": null,
              "tsigKeyNames": ["update-key", "xfr-key"]
            }
            """,
            reply.Expect(HttpStatusCode.OK).Json
        );
        Assert.DoesNotContain(Secret, reply.Json.GetRawText(), StringComparison.Ordinal);

        // The same user can't read the TSIG settings themselves.
        (await _web.V1Async(HttpMethod.Get, "settings/tsig-keys", session: session))
            .Expect(HttpStatusCode.Forbidden, "forbidden");
    }

    [Fact]
    public async Task APut_ReplacesEveryOption_AndReadsBackTheSame()
    {
        await CreatePrimaryAsync(_web, "options-put.test");
        object body = new
        {
            queryAccess = new { mode = "listed", networks = new[] { "192.168.1.0/24", "!192.168.1.5" } },
            transfer = new
            {
                mode = "zoneNameServersAndListed",
                networks = new[] { "192.0.2.0/24" },
                tsigKeys = new[] { "XFR-Key." },
            },
            notify = new { mode = "listed", servers = new[] { "192.0.2.53" } },
            updates = new
            {
                mode = "listed",
                networks = new[] { "192.168.1.0/24" },
                policies = new[]
                {
                    new
                    {
                        tsigKey = "update-key",
                        names = new[] { "*.dyn.options-put.test", "host.options-put.test" },
                        types = new[] { "A", "aaaa" },
                    },
                    new { tsigKey = "update-key", names = new[] { "txt.options-put.test" }, types = new[] { "TXT" } },
                },
            },
            primary = (object?)null,
            tsigKeyNames = new[] { "ignored" },
        };

        V1Reply put = await AsAdminAsync(_web, HttpMethod.Put, "zones/options-put.test/options", body);

        JsonElement written = put.Expect(HttpStatusCode.OK).Json;
        JsonElement read = (await AsAdminAsync(_web, HttpMethod.Get, "zones/options-put.test/options")).Json;
        Assert.Equal(written.GetRawText(), read.GetRawText());
        Assert.Equal(["xfr-key"], Strings(written.GetProperty("transfer").GetProperty("tsigKeys")));
        AssertJson(
            """
            [
              {
                "tsigKey": "update-key",
                "names": ["*.dyn.options-put.test", "host.options-put.test"],
                "types": ["A", "AAAA"]
              },
              { "tsigKey": "update-key", "names": ["txt.options-put.test"], "types": ["TXT"] }
            ]
            """,
            written.GetProperty("updates").GetProperty("policies")
        );

        AuthZoneInfo zone = _web.DnsServer.AuthZoneManager.GetAuthZoneInfo("options-put.test")
            ?? throw new InvalidOperationException("No zone.");
        Assert.Equal(AuthZoneQueryAccess.UseSpecifiedNetworkACL, zone.QueryAccess);
        Assert.Equal(["192.168.1.0/24", "!192.168.1.5"], zone.QueryAccessNetworkACL?.Select(static n => n.ToString()));
        Assert.Equal(AuthZoneTransfer.AllowZoneNameServersAndUseSpecifiedNetworkACL, zone.ZoneTransfer);
        Assert.Equal(AuthZoneNotify.SpecifiedNameServers, zone.Notify);
        Assert.Equal([IPAddress.Parse("192.0.2.53")], zone.NotifyNameServers);
        Assert.Equal(AuthZoneUpdate.UseSpecifiedNetworkACL, zone.Update);
        Assert.Equal(
            [DnsResourceRecordType.A, DnsResourceRecordType.AAAA],
            zone.UpdateSecurityPolicies?["update-key"]["*.dyn.options-put.test"]
        );

        // A key the zone already names is kept after it leaves the settings; a new unknown one isn't taken.
        _web.DnsServer.TsigKeys = new Dictionary<string, TsigKey>
        {
            ["update-key"] = new("update-key", Secret, TsigAlgorithm.HMAC_SHA256),
        };
        try
        {
            (await AsAdminAsync(_web, HttpMethod.Put, "zones/options-put.test/options", body))
                .Expect(HttpStatusCode.OK);
        }
        finally
        {
            _web.DnsServer.TsigKeys = new Dictionary<string, TsigKey>
            {
                ["xfr-key"] = new("xfr-key", Secret, TsigAlgorithm.HMAC_SHA256),
                ["update-key"] = new("update-key", Secret, TsigAlgorithm.HMAC_SHA256),
            };
        }
    }

    public static TheoryData<string, string> BadOptions => new()
    {
        { "queryAccess", "null" },
        { "queryAccess.mode", """{ "mode": "everyone", "networks": [] }""" },
        { "queryAccess.networks", """{ "mode": "listed", "networks": ["not a network"] }""" },
        { "transfer.mode", """{ "mode": "sometimes", "networks": [], "tsigKeys": [] }""" },
        { "transfer.tsigKeys", """{ "mode": "nobody", "networks": [], "tsigKeys": ["no-such-key"] }""" },
        { "notify.servers", """{ "mode": "listed", "servers": ["ns1.example"] }""" },
        { "updates.policies[0].names", Updates("update-key", "x.example", "A") },
        { "updates.policies[0].types", Updates("update-key", "options-bad.test", "NOTATYPE") },
        { "updates.policies[0].tsigKey", Updates(null, "options-bad.test", "A") },
        { "primary", """{ "servers": [] }""" },
    };

    /// <summary>An updates section holding one policy.</summary>
    private static string Updates(string? tsigKey, string name, string type) =>
        JsonSerializer.Serialize(
            new
            {
                mode = "nobody",
                networks = Array.Empty<string>(),
                policies = new[] { new { tsigKey, names = new[] { name }, types = new[] { type } } },
            }
        );

    [Theory]
    [MemberData(nameof(BadOptions))]
    public async Task ABadOption_IsRefusedUnderItsField_AndChangesNothing(string field, string section)
    {
        if (_web.DnsServer.AuthZoneManager.GetAuthZoneInfo("options-bad.test") is null)
            await CreatePrimaryAsync(_web, "options-bad.test");

        JsonElement before = (await AsAdminAsync(_web, HttpMethod.Get, "zones/options-bad.test/options")).Json;
        Dictionary<string, JsonElement> body = new(StringComparer.Ordinal);
        foreach (JsonProperty property in before.EnumerateObject())
            body[property.Name] = property.Value;

        string top = field.Split('.')[0];
        using JsonDocument replacement = JsonDocument.Parse(section);
        body[top] = replacement.RootElement.Clone();

        V1Reply reply = await AsAdminAsync(_web, HttpMethod.Put, "zones/options-bad.test/options", body);

        Assert.Contains(field, RefusedFields(reply));
        Assert.Equal(
            before.GetRawText(),
            (await AsAdminAsync(_web, HttpMethod.Get, "zones/options-bad.test/options")).Json.GetRawText()
        );
    }

    /// <summary>A forwarder has no name servers of its own, so no setting may name them.</summary>
    [Fact]
    public async Task AForwarder_RefusesModesThatNameTheZonesNameServers()
    {
        (await AsAdminAsync(
            _web,
            HttpMethod.Post,
            "zones",
            new { name = "options-fwd.test", type = "forwarder", forwarder = new { address = "192.0.2.53" } }
        )).Expect(HttpStatusCode.Created);

        V1Reply reply = await AsAdminAsync(
            _web,
            HttpMethod.Put,
            "zones/options-fwd.test/options",
            new
            {
                queryAccess = new { mode = "zoneNameServers", networks = Array.Empty<string>() },
                transfer = new { mode = "zoneNameServers", networks = None, tsigKeys = None },
                notify = new { mode = "zoneNameServersAndListed", servers = None },
                updates = new { mode = "zoneNameServers", networks = None, policies = Array.Empty<object>() },
                primary = (object?)null,
            }
        );

        Assert.Equal(["notify.mode", "queryAccess.mode", "transfer.mode", "updates.mode"], RefusedFields(reply));
        Assert.Equal(["Must be nobody, anyone, privateNetworks, or listed."], Messages(reply, "queryAccess.mode"));
    }
}
