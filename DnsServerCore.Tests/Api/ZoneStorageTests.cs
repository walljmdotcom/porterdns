using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using DnsServerCore.Dns.ZoneManagers;
using DnsServerCore.Dns.Zones;
using DnsServerCore.Tests.Auth;
using DnsServerCore.Tests.EndToEnd;
using DnsServerCore.Tests.Zones;
using TechnitiumLibrary.Net;
using TechnitiumLibrary.Net.Dns;
using Xunit;
using static DnsServerCore.Tests.Api.ZoneCalls;

namespace DnsServerCore.Tests.Api;

/// <summary>
/// Each zone change made through the API is in porter.db when its call returns, and a restart reads every zone back
/// as it was. Each test has a server of its own, since it restarts it.
/// </summary>
public sealed class ZoneStorageTests
{
    private const string Secret = "c2VjcmV0LXNlY3JldC1zZWNyZXQtc2VjcmV0IQ==";

    /// <summary>
    /// Records with their comments, expiry, and enabled flag; a zone turned off; every option; signing and a key
    /// added; a zone file imported and replaced; a clone; a conversion; and a delete. Each is checked in porter.db
    /// right after its call, on porter.db's own connection, and after a restart every zone describes the same.
    /// </summary>
    [Fact]
    public async Task EveryNewApiChange_IsInPorterDbWhenItReturns_AndSurvivesARestart()
    {
        await using WebServiceHarness web = await WebServiceHarness.StartAsync();
        string folder = web.WebService.ConfigFolder;
        UseTsigKeys(web);

        await CreatePrimaryAsync(web, "kept.test");
        Assert.Contains("kept.test", await ZoneStore.NamesAsync(folder));

        object hostBody = Body("host", "A", """{"address":"192.0.2.1"}""", "the host", 86400);
        JsonElement host = await AddRecordAsync(web, "kept.test", hostBody);
        Assert.Equal(
            "the host|86400",
            await ValueAsync(folder, RecordColumn("kept.test", "host.kept.test", 1, "r.comments||'|'||r.expiry_ttl"))
        );

        // A signed zone holds no turned-off records, so signing gets a zone of its own.
        await CreatePrimaryAsync(web, "signed.test");
        await AddRecordAsync(web, "signed.test", Body("host", "A", """{"address":"192.0.2.2"}"""));
        (await AsAdminAsync(web, HttpMethod.Post, "zones/signed.test/dnssec/sign", Ecdsa(null)))
            .Expect(HttpStatusCode.OK);
        Assert.Equal(2L, await CountAsync(folder, "zone_dnssec_keys", "signed.test"));
        Assert.True((long)(await RecordCountAsync(folder, "signed.test", "host.signed.test") ?? 0L) > 1);

        (await AsAdminAsync(web, HttpMethod.Post, "zones/signed.test/dnssec/keys", Ecdsa("zsk")))
            .Expect(HttpStatusCode.Created);
        Assert.Equal(3L, await CountAsync(folder, "zone_dnssec_keys", "signed.test"));

        const string Delegation = """{"nameServer":"ns1.sub.kept.test","glue":["192.0.2.53"]}""";
        await AddRecordAsync(web, "kept.test", Body("sub", "NS", Delegation));
        Assert.Equal(1L, await CountAsync(folder, "zone_record_glue", "kept.test"));

        await AddRecordAsync(web, "kept.test", Body("opaque", "TYPE65400", """{"rdataHex":"DEADBEEF"}"""));
        Assert.Equal(
            "DEADBEEF",
            await ValueAsync(folder, RecordColumn("kept.test", "opaque.kept.test", 65400, "hex(r.rdata)"))
        );

        string hostPath = "zones/kept.test/records/" + host.GetProperty("id").GetString();
        (await AsAdminAsync(web, HttpMethod.Patch, hostPath, new { enabled = false, comment = "now off" }))
            .Expect(HttpStatusCode.OK);
        Assert.Equal(
            "now off|1",
            await ValueAsync(folder, RecordColumn("kept.test", "host.kept.test", 1, "r.comments || '|' || r.disabled"))
        );

        (await AsAdminAsync(web, HttpMethod.Patch, "zones/kept.test", new { enabled = false }))
            .Expect(HttpStatusCode.OK);
        Assert.Equal(1L, await ValueAsync(folder, "SELECT disabled FROM zones WHERE name = 'kept.test'"));

        (await AsAdminAsync(web, HttpMethod.Put, "zones/kept.test/options", OptionsBody())).Expect(HttpStatusCode.OK);
        Assert.Equal(4L, await CountAsync(folder, "zone_access", "kept.test"));
        Assert.Equal(3L, await CountAsync(folder, "zone_update_policies", "kept.test"));

        await CreatePrimaryAsync(web, "file.test");
        (await AsAdminAsync(web, HttpMethod.Post, "zones/file.test/import", ZoneFile("imported 300 IN A 192.0.2.9\n")))
            .Expect(HttpStatusCode.OK);
        Assert.Equal(1L, await RecordCountAsync(folder, "file.test", "imported.file.test"));
        (await AsAdminAsync(web, HttpMethod.Put, "zones/file.test/file", ZoneFile("replaced 300 IN TXT \"x\"\n")))
            .Expect(HttpStatusCode.OK);
        Assert.Equal(0L, await RecordCountAsync(folder, "file.test", "imported.file.test"));
        Assert.Equal(1L, await RecordCountAsync(folder, "file.test", "replaced.file.test"));

        (await AsAdminAsync(web, HttpMethod.Post, "zones/file.test/clone", new { name = "copy.test" }))
            .Expect(HttpStatusCode.Created);
        Assert.Equal(1L, await RecordCountAsync(folder, "copy.test", "replaced.copy.test"));

        object forwarder = new { name = "fwd.test", type = "forwarder", forwarder = new { address = "192.0.2.53" } };
        (await AsAdminAsync(web, HttpMethod.Post, "zones", forwarder)).Expect(HttpStatusCode.Created);
        Assert.Equal((long)AuthZoneType.Forwarder, await ZoneTypeAsync(folder, "fwd.test"));
        (await AsAdminAsync(web, HttpMethod.Post, "zones/fwd.test/convert", new { type = "primary" }))
            .Expect(HttpStatusCode.OK);
        Assert.Equal((long)AuthZoneType.Primary, await ZoneTypeAsync(folder, "fwd.test"));

        await CreatePrimaryAsync(web, "gone.test");
        (await AsAdminAsync(web, HttpMethod.Delete, "zones/gone.test")).Expect(HttpStatusCode.NoContent);
        Assert.DoesNotContain("gone.test", await ZoneStore.NamesAsync(folder));

        List<string> before = ZoneStore.Describe(web.DnsServer.AuthZoneManager);

        await web.WebService.StopAsync();
        await web.WebService.StartAsync(throwIfBindFails: true);

        Assert.Equal(before, ZoneStore.Describe(web.DnsServer.AuthZoneManager));
        Assert.Null(web.DnsServer.AuthZoneManager.GetAuthZoneInfo("gone.test"));
    }

    /// <summary>The old API's zone calls are in porter.db when they return, as the new API's are.</summary>
    [Fact]
    public async Task OldApiZoneChanges_AreInPorterDbWhenTheyReturn()
    {
        await using WebServiceHarness web = await WebServiceHarness.StartAsync();
        string folder = web.WebService.ConfigFolder;
        string admin = await web.AdminTokenAsync();

        (await web.CallAsync("/api/zones/create", admin, ("zone", "old-api.test"), ("type", "Primary"))).EnsureOk();
        Assert.Contains("old-api.test", await ZoneStore.NamesAsync(folder));

        (await web.CallAsync(
            "/api/zones/records/add",
            admin,
            ("zone", "old-api.test"),
            ("domain", "host.old-api.test"),
            ("type", "A"),
            ("ipAddress", "192.0.2.7"),
            ("comments", "added the old way")
        )).EnsureOk();
        Assert.Equal(
            "added the old way",
            await ValueAsync(folder, RecordColumn("old-api.test", "host.old-api.test", 1, "comments"))
        );

        (await web.CallAsync("/api/zones/disable", admin, ("zone", "old-api.test"))).EnsureOk();
        Assert.Equal(1L, await ValueAsync(folder, "SELECT disabled FROM zones WHERE name = 'old-api.test'"));

        (await web.CallAsync("/api/zones/delete", admin, ("zone", "old-api.test"))).EnsureOk();
        Assert.DoesNotContain("old-api.test", await ZoneStore.NamesAsync(folder));
    }

    /// <summary>
    /// A secondary zone's copy, its primary servers, and how it fetches them are in porter.db once it is made, and a
    /// restart with the primary gone still serves the copy it kept.
    /// </summary>
    [Fact]
    public async Task ASecondaryZone_KeepsItsCopyThroughARestart()
    {
        await using WebServiceHarness web = await WebServiceHarness.StartAsync();
        string folder = web.WebService.ConfigFolder;
        List<string> before;

        await using (LoopbackServer primary = await LoopbackServer.StartAsync())
        {
            AuthZoneInfo source = primary.Server.AuthZoneManager.CreatePrimaryZone("copied.test", false)
                ?? throw new InvalidOperationException("Zone exists.");
            source.Notify = AuthZoneNotify.None;
            source.ZoneTransfer = AuthZoneTransfer.UseSpecifiedNetworkACL;
            source.ZoneTransferNetworkACL = [NetworkAccessControl.Parse("127.0.0.0/8")];
            string address = "127.0.0.1:" + primary.EndPoints[0].Port;

            (await AsAdminAsync(
                web,
                HttpMethod.Post,
                "zones",
                new { name = "copied.test", type = "secondary", primaryServers = new[] { address } }
            )).Expect(HttpStatusCode.Created);

            Assert.Equal(
                address,
                await ValueAsync(folder, "SELECT s.address FROM zone_primary_name_servers s JOIN zones z "
                    + "ON z.id = s.zone_id WHERE z.name = 'copied.test'")
            );
            Assert.Equal(
                (long)DnsTransportProtocol.Tcp,
                await ValueAsync(folder, "SELECT primary_transfer_protocol FROM zones WHERE name = 'copied.test'")
            );
            Assert.Equal(1L, await RecordCountAsync(folder, "copied.test", "copied.test", type: 6));

            // The first transfer runs after the call returns, and the engine saves what it copies within seconds.
            await Blocking.DnsRequest.WaitUntilAsync(
                () => Task.FromResult(
                    web.DnsServer.AuthZoneManager.GetAuthZoneInfo("copied.test") is { IsExpired: false }
                ),
                "the secondary zone's first transfer"
            );
            before = ZoneStore.Describe(web.DnsServer.AuthZoneManager, "copied.test");
        }

        await web.WebService.StopAsync();
        await web.WebService.StartAsync(throwIfBindFails: true);

        Assert.Equal(before, ZoneStore.Describe(web.DnsServer.AuthZoneManager, "copied.test"));
    }

    public static TheoryData<string, string> Damage => new()
    {
        { "UPDATE zones SET type = 9", "its zone type 9 isn't one the server knows" },
        { "UPDATE zones SET query_access = 77", "its query access 77 isn't one the server knows" },
        { "UPDATE zones SET zone_transfer = NULL", "it has no zone transfer" },
        { "DELETE FROM zone_records WHERE type = 6", "it has no SOA record" },
        { "UPDATE zone_records SET rdata = x'01' WHERE type = 1", "zone 'damaged.test': " },
        { "UPDATE zone_records SET name = 'elsewhere.example' WHERE type = 1", "zone 'damaged.test': " },
        { "UPDATE zone_dnssec_keys SET private_key = x'00'", "zone 'damaged.test': " },
        { "UPDATE zone_dnssec_keys SET algorithm = 200", "its DNSSEC key algorithm 200 isn't one the server knows" },
        { "DELETE FROM zone_import", "it holds zones but no record of their import" },
    };

    /// <summary>
    /// A start over zone data the server can't take fails and says what's wrong, rather than start with the zone
    /// missing, and leaves porter.db as it was.
    /// </summary>
    [Theory]
    [MemberData(nameof(Damage))]
    public async Task DamagedZones_FailTheStart(string damage, string reason)
    {
        await using WebServiceHarness web = await WebServiceHarness.StartAsync();
        await CreatePrimaryAsync(web, "damaged.test");
        await AddRecordAsync(web, "damaged.test", Body("host", "A", """{"address":"192.0.2.1"}"""));
        (await AsAdminAsync(web, HttpMethod.Post, "zones/damaged.test/dnssec/sign", Ecdsa(null)))
            .Expect(HttpStatusCode.OK);
        await web.WebService.StopAsync();

        string folder = web.WebService.ConfigFolder;
        await AuthStore.ExecuteAsync(folder, damage);
        const string Stored = "SELECT r.name, r.type, hex(r.rdata) FROM zone_records r ORDER BY r.zone_id, r.position";
        List<object?[]> rows = await AuthStore.RowsAsync(folder, Stored);

        InvalidDataException refused = await Assert.ThrowsAsync<InvalidDataException>(
            () => web.WebService.StartAsync(throwIfBindFails: true)
        );

        Assert.StartsWith("porter.db's zones are damaged: ", refused.Message, StringComparison.Ordinal);
        Assert.Contains(reason, refused.Message, StringComparison.Ordinal);
        Assert.Equal(rows, await AuthStore.RowsAsync(folder, Stored));
    }

    private static void UseTsigKeys(WebServiceHarness web) =>
        web.DnsServer.TsigKeys = new Dictionary<string, TsigKey>
        {
            ["xfr-key"] = new("xfr-key", Secret, TsigAlgorithm.HMAC_SHA256),
            ["update-key"] = new("update-key", Secret, TsigAlgorithm.HMAC_SHA256),
        };

    private static object OptionsBody() =>
        new
        {
            queryAccess = new { mode = "listed", networks = new[] { "192.168.1.0/24", "!192.168.1.5" } },
            transfer = new
            {
                mode = "zoneNameServersAndListed",
                networks = new[] { "192.0.2.0/24" },
                tsigKeys = new[] { "xfr-key" },
            },
            notify = new { mode = "listed", servers = new[] { "192.0.2.53" } },
            updates = new
            {
                mode = "listed",
                networks = new[] { "192.168.1.0/24" },
                policies = new[]
                {
                    new { tsigKey = "update-key", names = new[] { "host.kept.test" }, types = new[] { "A", "AAAA" } },
                    new { tsigKey = "update-key", names = new[] { "txt.kept.test" }, types = new[] { "TXT" } },
                },
            },
            primary = (object?)null,
        };

    private static System.Text.Json.Nodes.JsonObject Body(
        string name,
        string type,
        string data,
        string? comment = null,
        long? expirySeconds = null
    )
    {
        System.Text.Json.Nodes.JsonObject body = ZoneRecordTests.Body(name, type, data);
        if (comment is not null)
            body["comment"] = comment;

        if (expirySeconds is long seconds)
            body["expirySeconds"] = seconds;

        return body;
    }

    /// <summary>A body that signs with ECDSA P-256, or with <paramref name="type"/>, adds a key of it.</summary>
    private static object Ecdsa(string? type) =>
        type is null ? (object)new { algorithm = "ECDSAP256SHA256" } : new { type, algorithm = "ECDSAP256SHA256" };

    private static async Task<JsonElement> AddRecordAsync(WebServiceHarness web, string zone, object body) =>
        (await AsAdminAsync(web, HttpMethod.Post, "zones/" + zone + "/records", body))
            .Expect(HttpStatusCode.Created).Json;

    /// <param name="column">An expression over the record's row, which is <c>r</c>.</param>
    private static string RecordColumn(string zone, string name, int type, string column) =>
        "SELECT " + column + " FROM zone_records r JOIN zones z ON z.id = r.zone_id WHERE z.name = '" + zone
        + "' AND r.name = '" + name + "' AND r.type = " + type;

    private static Task<object?> RecordCountAsync(string folder, string zone, string name, int? type = null) =>
        ValueAsync(
            folder,
            "SELECT count(*) FROM zone_records r JOIN zones z ON z.id = r.zone_id WHERE z.name = '" + zone
            + "' AND r.name = '" + name + "'" + (type is int t ? " AND r.type = " + t : "")
        );

    /// <summary>How many rows of a table with a zone_id column belong to the zone.</summary>
    private static Task<object?> CountAsync(string folder, string table, string zone) =>
        ValueAsync(
            folder,
            "SELECT count(*) FROM " + table + " t JOIN zones z ON z.id = t.zone_id WHERE z.name = '" + zone + "'"
        );

    private static Task<object?> ZoneTypeAsync(string folder, string zone) =>
        ValueAsync(folder, "SELECT type FROM zones WHERE name = '" + zone + "'");

    /// <summary>The one value a query reads from porter.db, on its own connection.</summary>
    private static async Task<object?> ValueAsync(string configFolder, string sql) =>
        Assert.Single(Assert.Single(await AuthStore.RowsAsync(configFolder, sql)));
}
