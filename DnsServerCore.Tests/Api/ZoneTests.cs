using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using DnsServerCore.Auth;
using DnsServerCore.Dns.Dnssec;
using DnsServerCore.Dns.ResourceRecords;
using DnsServerCore.Dns.ZoneManagers;
using DnsServerCore.Dns.Zones;
using DnsServerCore.Tests.Auth;
using DnsServerCore.Tests.EndToEnd;
using TechnitiumLibrary.Net;
using TechnitiumLibrary.Net.Dns;
using TechnitiumLibrary.Net.Dns.ResourceRecords;
using Xunit;
using static DnsServerCore.Tests.Api.ZoneCalls;

namespace DnsServerCore.Tests.Api;

/// <summary>
/// /api/v1/zones: listing, creating each type, turning zones on and off, deleting, cloning, converting, and
/// resyncing, with the zones section and per-zone grants checked on each.
/// </summary>
public sealed class ZoneTests : IClassFixture<RunningWebService>
{
    private readonly WebServiceHarness _web;

    public ZoneTests(RunningWebService running)
    {
        _web = running.Harness;
    }

    private AuthZoneManager Zones => _web.DnsServer.AuthZoneManager;

    [Fact]
    public async Task APrimaryZone_IsCreatedListedTurnedOffAndDeleted()
    {
        JsonElement created = (await AsAdminAsync(
            _web,
            HttpMethod.Post,
            "zones",
            new { name = "Life.Test.", type = "primary" }
        )).Expect(HttpStatusCode.Created).Json;

        Assert.Equal(
            ["name", "type", "enabled", "dnssec", "serial", "lastModifiedAt", "sync", "expiresAt", "notifyFailed"],
            created.EnumerateObject().Select(static field => field.Name)
        );
        Assert.Equal("life.test", created.GetProperty("name").GetString());
        Assert.Equal("primary", created.GetProperty("type").GetString());
        Assert.True(created.GetProperty("enabled").GetBoolean());
        Assert.Equal("unsigned", created.GetProperty("dnssec").GetString());
        Assert.True(created.GetProperty("serial").GetUInt32() > 0);
        Assert.Equal(JsonValueKind.Null, created.GetProperty("sync").ValueKind);
        Assert.Equal(JsonValueKind.Null, created.GetProperty("expiresAt").ValueKind);
        Assert.Empty(created.GetProperty("notifyFailed").EnumerateArray());

        (await AsAdminAsync(_web, HttpMethod.Post, "zones", new { name = "life.test", type = "primary" }))
            .Expect(HttpStatusCode.Conflict, "conflict");

        Assert.Contains("life.test", Names((await AsAdminAsync(_web, HttpMethod.Get, "zones")).Json));
        Assert.Equal(
            created.GetRawText(),
            (await AsAdminAsync(_web, HttpMethod.Get, "zones/LIFE.test.")).Expect(HttpStatusCode.OK).Json.GetRawText()
        );

        V1Reply off = await AsAdminAsync(_web, HttpMethod.Patch, "zones/life.test", new { enabled = false });
        Assert.False(off.Expect(HttpStatusCode.OK).Json.GetProperty("enabled").GetBoolean());
        Assert.True(Zones.GetAuthZoneInfo("life.test")?.Disabled);
        Assert.Equal(
            ["enabled"],
            RefusedFields(await AsAdminAsync(_web, HttpMethod.Patch, "zones/life.test", new { enabled = "no" }))
        );

        (await AsAdminAsync(_web, HttpMethod.Delete, "zones/life.test")).Expect(HttpStatusCode.NoContent);
        Assert.Null(Zones.GetAuthZoneInfo("life.test"));
        Assert.Null(_web.AuthManager.GetPermission(PermissionSection.Zones, "life.test"));

        // A zone that doesn't exist answers as one with no grant, for the admin too.
        AssertForbidden(await AsAdminAsync(_web, HttpMethod.Get, "zones/life.test"), "view", "life.test");
    }

    [Theory]
    [InlineData("192.168.5.0/24", "5.168.192.in-addr.arpa")]
    [InlineData("10.1.2.3", "3.2.1.10.in-addr.arpa")]
    [InlineData("bücher.test", "xn--bcher-kva.test")]
    public async Task AZoneName_CanBeAnAddressOrNetworkForItsReverseZone(string given, string stored)
    {
        JsonElement created = await CreatePrimaryAsync(_web, given);

        Assert.Equal(stored, created.GetProperty("name").GetString());
        Assert.NotNull(Zones.GetAuthZoneInfo(stored));
    }

    public static TheoryData<string, string> BadCreates => new()
    {
        { """{ "type": "primary" }""", "name" },
        { """{ "name": "bad name!.test", "type": "primary" }""", "name" },
        { """{ "name": ".", "type": "primary" }""", "name" },
        { """{ "name": "x.test" }""", "type" },
        { """{ "name": "x.test", "type": "catalog" }""", "type" },
        { """{ "name": "x.test", "type": "primary", "primaryServers": ["192.0.2.1"] }""", "primaryServers" },
        { """{ "name": "x.test", "type": "primary", "forwarder": { "address": "192.0.2.1" } }""", "forwarder" },
        { """{ "name": "x.test", "type": "stub", "zoneFile": "" }""", "zoneFile" },
        { """{ "name": "x.test", "type": "stub", "tsigKey": "k" }""", "tsigKey" },
        { """{ "name": "x.test", "type": "secondary", "primaryServers": ["not a server!"] }""", "primaryServers" },
        { """{ "name": "x.test", "type": "secondary", "transferProtocol": "udp" }""", "transferProtocol" },
        { """{ "name": "x.test", "type": "secondary", "tsigKey": "no-such-key" }""", "tsigKey" },
        { """{ "name": "x.test", "type": "forwarder" }""", "forwarder" },
        { """{ "name": "x.test", "type": "forwarder", "forwarder": { "protocol": "x", "address": "1.1.1.1" } }""",
            "forwarder.protocol" },
        { """{ "name": "x.test", "type": "forwarder", "forwarder": { "address": "" } }""", "forwarder.address" },
        {
            """
            {
              "name": "x.test",
              "type": "forwarder",
              "forwarder": { "address": "1.1.1.1", "proxy": { "type": "http" } }
            }
            """,
            "forwarder.proxy.address,forwarder.proxy.port"
        },
        { """{ "name": "x.test", "type": "primary", "zoneFile": "@ 300 IN A 192.0.2.1\nbad line here" }""",
            "zoneFile" },
    };

    [Theory]
    [MemberData(nameof(BadCreates))]
    public async Task ABadCreate_IsRefusedUnderItsFieldAndMakesNothing(string body, string fields)
    {
        V1Reply reply = await AsAdminAsync(
            _web,
            HttpMethod.Post,
            "zones",
            new StringContent(body, System.Text.Encoding.UTF8, "application/json")
        );

        Assert.Equal(fields.Split(','), RefusedFields(reply));
        Assert.Null(Zones.GetAuthZoneInfo("x.test"));
    }

    [Fact]
    public async Task AZoneFileThatCantBeRead_NamesTheLine()
    {
        V1Reply reply = await AsAdminAsync(
            _web,
            HttpMethod.Post,
            "zones",
            new { name = "badfile.test", type = "primary", zoneFile = "@ 300 IN A 192.0.2.1\nhost 300 IN A nope\n" }
        );

        Assert.Equal(["zoneFile"], RefusedFields(reply));
        Assert.Equal(["Line 2 couldn't be read."], Messages(reply, "zoneFile"));
        Assert.DoesNotContain("parser", reply.Json.GetRawText(), StringComparison.Ordinal);
        Assert.Null(Zones.GetAuthZoneInfo("badfile.test"));
    }

    [Fact]
    public async Task APrimaryZone_CanStartFromAZoneFile_WhoseNsAndSoaReplaceTheMadeOnes()
    {
        const string file = """
            @     3600 IN SOA ns1.file.test. admin.file.test. 5 7200 1800 1209600 600
            @     3600 IN NS  ns1.file.test.
            ns1   300  IN A   192.0.2.53
            host  300  IN A   192.0.2.1 ; the printer
            """;

        object body = new { name = "file.test", type = "primary", zoneFile = file };
        (await AsAdminAsync(_web, HttpMethod.Post, "zones", body)).Expect(HttpStatusCode.Created);

        DnsNSRecordData ns = (DnsNSRecordData)Assert.Single(
            Zones.GetRecords("file.test", "file.test", DnsResourceRecordType.NS)
        ).RDATA;
        Assert.Equal("ns1.file.test", ns.NameServer);
        Assert.Equal("ns1.file.test", SoaOf("file.test").PrimaryNameServer);
        DnsResourceRecord host = Zones.GetRecords("file.test", "host.file.test", DnsResourceRecordType.A)[0];
        Assert.Equal("the printer", host.GetAuthGenericRecordInfo().Comments);
    }

    [Fact]
    public async Task AForwarderZone_HoldsItsForwarder()
    {
        V1Reply created = await AsAdminAsync(
            _web,
            HttpMethod.Post,
            "zones",
            new
            {
                name = "fwd-made.test",
                type = "forwarder",
                forwarder = new { protocol = "tcp", address = "192.0.2.53", dnssecValidation = true },
            }
        );

        Assert.Equal("forwarder", created.Expect(HttpStatusCode.Created).Json.GetProperty("type").GetString());
        DnsForwarderRecordData fwd = (DnsForwarderRecordData)Assert.Single(
            Zones.GetRecords("fwd-made.test", "fwd-made.test", DnsResourceRecordType.FWD)
        ).RDATA;
        Assert.Equal(DnsTransportProtocol.Tcp, fwd.Protocol);
        Assert.Equal("192.0.2.53", fwd.Forwarder);
        Assert.True(fwd.DnssecValidation);
    }

    /// <summary>
    /// A secondary zone copies from a primary on another loopback server. It reports where it copies from, takes
    /// new primary settings, resyncs on request, takes no imported records, and converts to a primary keeping its
    /// options.
    /// </summary>
    [Fact]
    public async Task ASecondaryZone_CopiesFromItsPrimary()
    {
        await using LoopbackServer primary = await LoopbackServer.StartAsync();
        AuthZoneInfo source = primary.Server.AuthZoneManager.CreatePrimaryZone("copied.test", false)
            ?? throw new InvalidOperationException("Zone exists.");
        source.Notify = AuthZoneNotify.None;
        source.ZoneTransfer = AuthZoneTransfer.UseSpecifiedNetworkACL;
        source.ZoneTransferNetworkACL = [NetworkAccessControl.Parse("127.0.0.0/8")];
        string address = "127.0.0.1:" + primary.EndPoints[0].Port;

        JsonElement secondary = (await AsAdminAsync(
            _web,
            HttpMethod.Post,
            "zones",
            new { name = "copied.test", type = "secondary", primaryServers = new[] { address } }
        )).Expect(HttpStatusCode.Created).Json;

        Assert.Equal("secondary", secondary.GetProperty("type").GetString());
        JsonElement sync = secondary.GetProperty("sync");
        Assert.Equal([address], Strings(sync.GetProperty("primaryServers")));
        Assert.False(sync.GetProperty("validationFailed").GetBoolean());

        JsonElement options = (await AsAdminAsync(_web, HttpMethod.Get, "zones/copied.test/options")).Json;
        Assert.Equal(
            """{"servers":["127.0.0.1:PORT"],"transferProtocol":"tcp","tsigKey":null,"validateZone":false}"""
                .Replace("PORT", primary.EndPoints[0].Port.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    StringComparison.Ordinal),
            options.GetProperty("primary").GetRawText()
        );
        Assert.Equal(JsonValueKind.Null, options.GetProperty("updates").GetProperty("policies").ValueKind);

        (await AsAdminAsync(_web, HttpMethod.Post, "zones/copied.test/resync")).Expect(HttpStatusCode.Accepted);
        (await AsAdminAsync(_web, HttpMethod.Post, "zones/copied.test/import", ZoneFile("host 300 IN A 192.0.2.1")))
            .Expect(HttpStatusCode.Conflict, "conflict");

        Dictionary<string, object?> edited = new(StringComparer.Ordinal)
        {
            ["queryAccess"] = options.GetProperty("queryAccess"),
            ["transfer"] = options.GetProperty("transfer"),
            ["notify"] = options.GetProperty("notify"),
            ["updates"] = new { mode = "listed", networks = new[] { "192.168.1.0/24" }, policies = (object?)null },
            ["primary"] = new
            {
                servers = new[] { address },
                transferProtocol = "tcp",
                tsigKey = (string?)null,
                validateZone = true,
            },
        };
        (await AsAdminAsync(_web, HttpMethod.Put, "zones/copied.test/options", edited)).Expect(HttpStatusCode.OK);
        Assert.True(Zones.GetAuthZoneInfo("copied.test")?.ValidateZone);
        Assert.Equal(AuthZoneUpdate.UseSpecifiedNetworkACL, Zones.GetAuthZoneInfo("copied.test")?.Update);

        // Converting the secondary keeps it disabled and keeps its query access.
        AuthZoneInfo copy = Zones.GetAuthZoneInfo("copied.test") ?? throw new InvalidOperationException("No zone.");
        copy.Disabled = true;
        copy.QueryAccess = AuthZoneQueryAccess.AllowOnlyPrivateNetworks;
        JsonElement converted = (await AsAdminAsync(
            _web,
            HttpMethod.Post,
            "zones/copied.test/convert",
            new { type = "primary" }
        )).Expect(HttpStatusCode.OK).Json;

        Assert.Equal("primary", converted.GetProperty("type").GetString());
        Assert.False(converted.GetProperty("enabled").GetBoolean());
        Assert.Equal(JsonValueKind.Null, converted.GetProperty("sync").ValueKind);
        Assert.Equal(AuthZoneQueryAccess.AllowOnlyPrivateNetworks, Zones.GetAuthZoneInfo("copied.test")?.QueryAccess);

        (await AsAdminAsync(_web, HttpMethod.Post, "zones/copied.test/resync"))
            .Expect(HttpStatusCode.Conflict, "conflict");
    }

    /// <summary>
    /// A stub zone asks its primaries on port 53, which a test can't listen on, so this one is made through the
    /// engine without its first SOA; the API reads it, resyncs it, and refuses a primary on another port.
    /// </summary>
    [Fact]
    public async Task AStubZone_AsksItsPrimariesOnPort53()
    {
        string offPort = "127.0.0.1:" + LoopbackPorts.Free();
        V1Reply refused = await AsAdminAsync(
            _web,
            HttpMethod.Post,
            "zones",
            new { name = "stubbed.test", type = "stub", primaryServers = new[] { offPort } }
        );
        Assert.Equal(["primaryServers"], RefusedFields(refused));
        Assert.Equal(
            ["'" + offPort + "' isn't on port 53, which a stub zone asks."],
            Messages(refused, "primaryServers")
        );

        AuthZoneInfo stub = await Zones.CreateStubZoneAsync(
            "stubbed.test",
            [NameServerAddress.Parse("127.0.0.9")],
            ignoreSoaFailure: true
        ) ?? throw new InvalidOperationException("Zone exists.");
        _web.AuthManager.GrantNewZone(stub.Name, UserNamed(_web, "admin"));

        JsonElement zone = (await AsAdminAsync(_web, HttpMethod.Get, "zones/stubbed.test"))
            .Expect(HttpStatusCode.OK).Json;
        Assert.Equal("stub", zone.GetProperty("type").GetString());
        Assert.True(zone.GetProperty("sync").GetProperty("expired").GetBoolean());

        JsonElement options = (await AsAdminAsync(_web, HttpMethod.Get, "zones/stubbed.test/options")).Json;
        Assert.Equal(JsonValueKind.Null, options.GetProperty("transfer").ValueKind);
        Assert.Equal(
            """{"servers":["127.0.0.9"],"transferProtocol":null,"tsigKey":null,"validateZone":null}""",
            options.GetProperty("primary").GetRawText()
        );

        V1Reply badOptions = await AsAdminAsync(
            _web,
            HttpMethod.Put,
            "zones/stubbed.test/options",
            new
            {
                queryAccess = new { mode = "zoneNameServers", networks = Array.Empty<string>() },
                transfer = new { mode = "nobody", networks = Array.Empty<string>(), tsigKeys = Array.Empty<string>() },
                notify = (object?)null,
                updates = (object?)null,
                primary = new { servers = new[] { offPort } },
            }
        );
        Assert.Equal(["primary.servers", "queryAccess.mode", "transfer"], RefusedFields(badOptions));

        (await AsAdminAsync(_web, HttpMethod.Post, "zones/stubbed.test/resync")).Expect(HttpStatusCode.Accepted);
        V1Reply convert = await AsAdminAsync(
            _web,
            HttpMethod.Post,
            "zones/stubbed.test/convert",
            new { type = "primary" }
        );
        Assert.Equal(["type"], RefusedFields(convert));
        (await AsAdminAsync(_web, HttpMethod.Post, "zones/stubbed.test/clone", new { name = "stub-clone.test" }))
            .Expect(HttpStatusCode.Conflict, "conflict");
    }

    [Fact]
    public async Task ASecondaryZoneWhosePrimaryDoesntAnswer_IsRefusedAndNotMade()
    {
        V1Reply reply = await AsAdminAsync(
            _web,
            HttpMethod.Post,
            "zones",
            new
            {
                name = "unanswered.test",
                type = "secondary",
                primaryServers = new[] { "127.0.0.1:" + LoopbackPorts.Free() },
            }
        );

        Assert.Equal(["primaryServers"], RefusedFields(reply));
        Assert.Null(Zones.GetAuthZoneInfo("unanswered.test"));
    }

    [Fact]
    public async Task ConvertingAForwarderToPrimary_WritesARealSoaAndKeepsOptions()
    {
        (await AsAdminAsync(
            _web,
            HttpMethod.Post,
            "zones",
            new { name = "fwd-to-primary.test", type = "forwarder", forwarder = new { address = "192.0.2.53" } }
        )).Expect(HttpStatusCode.Created);
        (await AsAdminAsync(_web, HttpMethod.Patch, "zones/fwd-to-primary.test", new { enabled = false }))
            .Expect(HttpStatusCode.OK);

        JsonElement converted = (await AsAdminAsync(
            _web,
            HttpMethod.Post,
            "zones/fwd-to-primary.test/convert",
            new { type = "primary" }
        )).Expect(HttpStatusCode.OK).Json;

        Assert.Equal("primary", converted.GetProperty("type").GetString());
        Assert.False(converted.GetProperty("enabled").GetBoolean());
        DnsResourceRecord soa =
            Zones.GetRecords("fwd-to-primary.test", "fwd-to-primary.test", DnsResourceRecordType.SOA)[0];
        Assert.Equal("hostadmin@fwd-to-primary.test", ((DnsSOARecordData)soa.RDATA).ResponsiblePerson);
        Assert.Equal(_web.DnsServer.ServerDomain, ((DnsSOARecordData)soa.RDATA).PrimaryNameServer);
        Assert.Equal(Zones.DefaultSoaRecordTtl, soa.OriginalTtlValue);
    }

    public static TheoryData<string, string, string> BadConverts => new()
    {
        { "primary", "primary", "The zone is already a primary zone." },
        { "primary", "secondary", "A zone can't be converted to a secondary zone." },
        { "primary", "stub", "A zone can't be converted to a stub zone." },
        { "primary", "catalog", "Must be primary or forwarder." },
        { "forwarder", "forwarder", "The zone is already a forwarder zone." },
    };

    [Theory]
    [MemberData(nameof(BadConverts))]
    public async Task AConvertTheZoneCantMake_IsRefusedUnderType(string from, string to, string message)
    {
        string zone = "convert-" + from + "-" + to + ".test";
        object body = from == "primary"
            ? new { name = zone, type = from }
            : new { name = zone, type = from, forwarder = new { address = "192.0.2.53" } };
        (await AsAdminAsync(_web, HttpMethod.Post, "zones", body)).Expect(HttpStatusCode.Created);

        V1Reply reply = await AsAdminAsync(_web, HttpMethod.Post, "zones/" + zone + "/convert", new { type = to });

        Assert.Equal(["type"], RefusedFields(reply));
        Assert.Equal([message], Messages(reply, "type"));
        Assert.Equal(from, ZoneEndpointsTypeOf(zone));
    }

    [Fact]
    public async Task ASignedPrimary_IsNotConvertedToAForwarder()
    {
        await CreatePrimaryAsync(_web, "signed-convert.test");
        Zones.SignPrimaryZone(
            "signed-convert.test",
            DnssecPrivateKey.Create(DnssecAlgorithm.ECDSAP256SHA256, DnssecPrivateKeyType.KeySigningKey),
            DnssecPrivateKey.Create(DnssecAlgorithm.ECDSAP256SHA256, DnssecPrivateKeyType.ZoneSigningKey),
            3600,
            false
        );

        (await AsAdminAsync(_web, HttpMethod.Post, "zones/signed-convert.test/convert", new { type = "forwarder" }))
            .Expect(HttpStatusCode.Conflict, "conflict");
        Assert.Equal("primary", ZoneEndpointsTypeOf("signed-convert.test"));
        JsonElement signed = (await AsAdminAsync(_web, HttpMethod.Get, "zones/signed-convert.test")).Json;
        Assert.Equal("nsec", signed.GetProperty("dnssec").GetString());
    }

    /// <summary>
    /// A clone takes the source's records, options, and grants, and the creator gets all three flags; its SOA
    /// names the responsible person a new zone gets.
    /// </summary>
    [Fact]
    public async Task ACloneCopiesRecordsOptionsAndGrants_WithItsOwnResponsiblePerson()
    {
        await CreatePrimaryAsync(_web, "clone-src.test");
        Zones.SetRecord("clone-src.test", new DnsResourceRecord(
            "host.clone-src.test",
            DnsResourceRecordType.A,
            DnsClass.IN,
            300,
            new DnsARecordData(IPAddress.Parse("192.0.2.1"))
        ));
        AuthZoneInfo source = Zones.GetAuthZoneInfo("clone-src.test")
            ?? throw new InvalidOperationException("No zone.");
        source.QueryAccess = AuthZoneQueryAccess.AllowOnlyPrivateNetworks;
        await _web.CreateUserAsync("zone-clone-viewer");
        GrantZone(_web, "clone-src.test", "zone-clone-viewer", PermissionFlag.View);

        JsonElement clone = (await AsAdminAsync(
            _web,
            HttpMethod.Post,
            "zones/clone-src.test/clone",
            new { name = "clone-dst.test" }
        )).Expect(HttpStatusCode.Created).Json;

        Assert.Equal("clone-dst.test", clone.GetProperty("name").GetString());
        Assert.Single(Zones.GetRecords("clone-dst.test", "host.clone-dst.test", DnsResourceRecordType.A));
        Assert.Equal(
            AuthZoneQueryAccess.AllowOnlyPrivateNetworks,
            Zones.GetAuthZoneInfo("clone-dst.test")?.QueryAccess
        );
        Assert.Equal("hostadmin@clone-dst.test", SoaOf("clone-dst.test").ResponsiblePerson);

        Permission grants = _web.AuthManager.GetPermission(PermissionSection.Zones, "clone-dst.test")
            ?? throw new InvalidOperationException("The clone has no grants.");
        Assert.Equal(PermissionFlag.View, grants.UserPermissions[UserNamed(_web, "zone-clone-viewer")]);
        Assert.Equal(PermissionFlag.ViewModifyDelete, grants.UserPermissions[UserNamed(_web, "admin")]);

        (await AsAdminAsync(_web, HttpMethod.Post, "zones/clone-src.test/clone", new { name = "clone-dst.test" }))
            .Expect(HttpStatusCode.Conflict, "conflict");
        Assert.Equal(
            ["name"],
            RefusedFields(await AsAdminAsync(_web, HttpMethod.Post, "zones/clone-src.test/clone", new { name = "" }))
        );
    }

    [Fact]
    public async Task CreatingAZone_GrantsItToTheCreatorAndTheAdministratorGroups()
    {
        string session = await UserSessionAsync(_web, "zone-maker", PermissionFlag.ViewModify);

        (await _web.V1Async(HttpMethod.Post, "zones", new { name = "made-by-user.test", type = "primary" }, session))
            .Expect(HttpStatusCode.Created);

        Permission grants = _web.AuthManager.GetPermission(PermissionSection.Zones, "made-by-user.test")
            ?? throw new InvalidOperationException("The zone has no grants.");
        Assert.Equal(PermissionFlag.ViewModifyDelete, grants.UserPermissions[UserNamed(_web, "zone-maker")]);
        Assert.Equal(
            ["Administrators", "DNS Administrators"],
            grants.GroupPermissions
                .Where(static grant => grant.Value == PermissionFlag.ViewModifyDelete)
                .Select(static grant => grant.Key.Name)
                .Order(StringComparer.Ordinal)
        );

        // Without zones: delete in the section, the zone's own grant isn't enough to delete it.
        AssertForbidden(
            await _web.V1Async(HttpMethod.Delete, "zones/made-by-user.test", session: session),
            "delete",
            null
        );
        JsonElement listed = (await _web.V1Async(HttpMethod.Get, "zones", session: session)).Json;
        Assert.Contains("made-by-user.test", Names(listed));
    }

    [Fact]
    public async Task EveryZoneEndpoint_ChecksTheGrantOnTheZone()
    {
        await CreatePrimaryAsync(_web, "withheld.test");
        await CreatePrimaryAsync(_web, "viewable.test");
        string session = await UserSessionAsync(_web, "zone-checked", PermissionFlag.ViewModifyDelete);
        GrantZone(_web, "viewable.test", "zone-checked", PermissionFlag.View);

        string[] listed = [.. Names((await _web.V1Async(HttpMethod.Get, "zones", session: session)).Json)];
        Assert.Contains("viewable.test", listed);
        Assert.DoesNotContain("withheld.test", listed);

        (HttpMethod Method, string Path, object? Body, string Flag)[] calls =
        [
            (HttpMethod.Get, "", null, "view"),
            (HttpMethod.Patch, "", new { enabled = false }, "modify"),
            (HttpMethod.Delete, "", null, "delete"),
            (HttpMethod.Post, "/clone", new { name = "never.test" }, "view"),
            (HttpMethod.Post, "/convert", new { type = "forwarder" }, "delete"),
            (HttpMethod.Post, "/resync", null, "modify"),
            (HttpMethod.Get, "/file", null, "view"),
            (HttpMethod.Put, "/file", ZoneFile("host 300 IN A 192.0.2.1"), "modify"),
            (HttpMethod.Post, "/import", ZoneFile("host 300 IN A 192.0.2.1"), "modify"),
            (HttpMethod.Get, "/options", null, "view"),
            (HttpMethod.Put, "/options", new { }, "delete"),
        ];

        foreach ((HttpMethod method, string path, object? body, string flag) in calls)
        {
            AssertForbidden(
                await _web.V1Async(method, "zones/withheld.test" + path, body, session),
                flag,
                "withheld.test"
            );
        }

        // View on the zone reads it; changing it needs more.
        (await _web.V1Async(HttpMethod.Get, "zones/viewable.test", session: session)).Expect(HttpStatusCode.OK);
        (await _web.V1Async(HttpMethod.Get, "zones/viewable.test/options", session: session))
            .Expect(HttpStatusCode.OK);
        AssertForbidden(
            await _web.V1Async(HttpMethod.Patch, "zones/viewable.test", new { enabled = false }, session),
            "modify",
            "viewable.test"
        );
        GrantZone(_web, "viewable.test", "zone-checked", PermissionFlag.ViewModify);
        AssertForbidden(
            await _web.V1Async(HttpMethod.Put, "zones/viewable.test/options", new { }, session),
            "delete",
            "viewable.test"
        );
        Assert.False(Zones.GetAuthZoneInfo("withheld.test")?.Disabled ?? true);
    }

    [Fact]
    public async Task TheZonesSection_IsCheckedBeforeTheZone()
    {
        await CreatePrimaryAsync(_web, "section.test");
        string session = await UserSessionAsync(_web, "zone-viewer", PermissionFlag.View);
        GrantZone(_web, "section.test", "zone-viewer", PermissionFlag.ViewModifyDelete);

        AssertForbidden(
            await _web.V1Async(HttpMethod.Post, "zones", new { name = "nope.test", type = "primary" }, session),
            "modify",
            null
        );
        AssertForbidden(
            await _web.V1Async(HttpMethod.Post, "zones/section.test/convert", new { type = "forwarder" }, session),
            "delete",
            null
        );
        (await _web.V1Async(HttpMethod.Get, "zones/section.test", session: session)).Expect(HttpStatusCode.OK);
    }

    [Fact]
    public async Task AToken_ActsWithItsOwnFlagsAndItsMakersZoneGrants()
    {
        string session = await UserSessionAsync(_web, "zone-token-maker", PermissionFlag.ViewModifyDelete);
        (string _, string viewOnly) = await _web.CreateApiTokenAsync(
            session,
            new Dictionary<string, object> { ["zones"] = WebServiceHarness.Flags(true) }
        );
        (string _, string full) = await _web.CreateApiTokenAsync(
            session,
            new Dictionary<string, object> { ["zones"] = WebServiceHarness.Flags(true, true, true) }
        );

        object body = new { name = "by-token.test", type = "primary" };
        AssertForbidden(await _web.V1WithTokenAsync(HttpMethod.Post, "zones", viewOnly, body), "modify", null);
        (await _web.V1WithTokenAsync(HttpMethod.Post, "zones", full, body)).Expect(HttpStatusCode.Created);

        Permission grants = _web.AuthManager.GetPermission(PermissionSection.Zones, "by-token.test")
            ?? throw new InvalidOperationException("The zone has no grants.");
        Assert.Equal(PermissionFlag.ViewModifyDelete, grants.UserPermissions[UserNamed(_web, "zone-token-maker")]);
        (await _web.V1WithTokenAsync(HttpMethod.Get, "zones/by-token.test", viewOnly)).Expect(HttpStatusCode.OK);
        (await _web.V1WithTokenAsync(HttpMethod.Delete, "zones/by-token.test", full)).Expect(HttpStatusCode.NoContent);
    }

    private DnsSOARecordData SoaOf(string zone) =>
        (DnsSOARecordData)Zones.GetRecords(zone, zone, DnsResourceRecordType.SOA)[0].RDATA;

    private string ZoneEndpointsTypeOf(string zone) =>
        DnsServerCore.Api.ZoneEndpoints.TypeName(
            Zones.GetAuthZoneInfo(zone)?.Type ?? throw new InvalidOperationException("No zone " + zone + ".")
        );
}
