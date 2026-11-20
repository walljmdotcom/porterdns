using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using DnsServerCore.Auth;
using DnsServerCore.Dns.Dnssec;
using DnsServerCore.Dns.ZoneManagers;
using DnsServerCore.Dns.Zones;
using DnsServerCore.Tests.Auth;
using DnsServerCore.Tests.Blocking;
using DnsServerCore.Tests.Zones;
using TechnitiumLibrary.Net.Dns.ResourceRecords;
using Xunit;
using static DnsServerCore.Tests.Api.ZoneCalls;

namespace DnsServerCore.Tests.Api;

/// <summary>
/// /api/v1/zones/{name}/dnssec: signing, unsigning, the proof and DNSKEY TTL, keys through their states, and the DS
/// records for the parent, with delete on the zone required for every change.
/// </summary>
/// <remarks>
/// Key states move on a timer. The lifecycle test makes every TTL and SOA timer zero, so each state change is due at
/// once, and runs the timer's callback itself, as <see cref="DnssecSigningTests"/> does.
/// </remarks>
public sealed class ZoneDnssecTests : IClassFixture<RunningWebService>
{
    private static readonly TimeSpan TimerPass = TimeSpan.FromSeconds(60);

    private readonly WebServiceHarness _web;

    public ZoneDnssecTests(RunningWebService running)
    {
        _web = running.Harness;
    }

    private AuthZoneManager Zones => _web.DnsServer.AuthZoneManager;

    [Fact]
    public async Task ASignedZone_ReportsItsKeys_ChangesItsProof_AndUnsigns()
    {
        const string zone = "sec-sign.test";
        await CreatePrimaryAsync(_web, zone);
        await RecordAsync(zone, "host", "A", """{"address":"192.0.2.1"}""");

        JsonElement signed = (await Send(HttpMethod.Post, zone, "sign", new
        {
            algorithm = "ECDSAP256SHA256",
            proof = "nsec3",
            nsec3Iterations = 0,
            nsec3SaltLength = 8,
            zskRolloverDays = 60,
            dnskeyTtl = 7200,
        })).Expect(HttpStatusCode.OK).Json;

        Assert.Equal(
            ["status", "nsec3Iterations", "nsec3SaltLength", "dnskeyTtl", "keys"],
            signed.EnumerateObject().Select(static field => field.Name)
        );
        Assert.Equal("nsec3", signed.GetProperty("status").GetString());
        Assert.Equal(0, signed.GetProperty("nsec3Iterations").GetInt32());
        Assert.Equal(8, signed.GetProperty("nsec3SaltLength").GetInt32());
        Assert.Equal(7200u, signed.GetProperty("dnskeyTtl").GetUInt32());

        JsonElement ksk = Key(signed, "ksk");
        Assert.Equal("ECDSAP256SHA256", ksk.GetProperty("algorithm").GetString());
        Assert.Equal(JsonValueKind.Null, ksk.GetProperty("keySize").ValueKind);
        Assert.Equal("published", ksk.GetProperty("state").GetString());
        Assert.NotEqual(JsonValueKind.Null, ksk.GetProperty("nextStateAt").ValueKind);
        Assert.Equal(0, ksk.GetProperty("rolloverDays").GetInt32());

        JsonElement zsk = Key(signed, "zsk");
        Assert.Equal("active", zsk.GetProperty("state").GetString());
        Assert.Equal(60, zsk.GetProperty("rolloverDays").GetInt32());
        Assert.Equal(
            zsk.GetProperty("stateChangedAt").GetDateTime().AddDays(60),
            zsk.GetProperty("nextRolloverAt").GetDateTime()
        );

        Assert.Equal(
            "nsec3",
            (await AsAdminAsync(_web, HttpMethod.Get, "zones/" + zone)).Json.GetProperty("dnssec").GetString()
        );
        JsonElement read = (await Send(HttpMethod.Get, zone, "")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(signed.GetRawText(), read.GetRawText());

        // Signing records show only when asked for.
        Assert.DoesNotContain("RRSIG", await TypesAsync(zone, ""));
        HashSet<string> withSigning = await TypesAsync(zone, "?dnssec=true&limit=1000");
        Assert.Superset(new HashSet<string> { "DNSKEY", "RRSIG", "NSEC3", "NSEC3PARAM" }, withSigning);
        JsonElement dnskey = Assert.Single(
            await ItemsAsync(zone, "?dnssec=true&type=DNSKEY"),
            static item => item.GetProperty("data").GetProperty("flags").GetInt32() == 257
        );
        Assert.Equal(ksk.GetProperty("keyTag").GetInt32(), dnskey.GetProperty("data").GetProperty("keyTag").GetInt32());

        (await Send(HttpMethod.Post, zone, "sign", new { algorithm = "ECDSAP256SHA256" }))
            .Expect(HttpStatusCode.Conflict, "conflict");

        // A signed zone takes no turned-off records and no ANAME or APP records.
        string hostId = Assert.Single(await ItemsAsync(zone, "?name=host")).GetProperty("id").GetString() ?? "";
        Assert.Equal(["enabled"], RefusedFields(await AsAdminAsync(_web, HttpMethod.Patch,
            "zones/" + zone + "/records/" + hostId, new { enabled = false })));
        Assert.Equal(["type"], RefusedFields(await AsAdminAsync(_web, HttpMethod.Post, "zones/" + zone + "/records",
            ZoneRecordTests.Body("flat", "ANAME", """{"target":"cdn.example"}"""))));

        JsonElement toNsec = (await Send(HttpMethod.Put, zone, "", new { proof = "nsec", dnskeyTtl = 7200 }))
            .Expect(HttpStatusCode.OK).Json;
        Assert.Equal("nsec", toNsec.GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, toNsec.GetProperty("nsec3Iterations").ValueKind);

        JsonElement toNsec3 = (await Send(HttpMethod.Put, zone, "", new
        {
            proof = "nsec3",
            nsec3Iterations = 5,
            nsec3SaltLength = 4,
            dnskeyTtl = 7200,
        })).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(5, toNsec3.GetProperty("nsec3Iterations").GetInt32());
        Assert.Equal(4, toNsec3.GetProperty("nsec3SaltLength").GetInt32());

        JsonElement reparameterized = (await Send(HttpMethod.Put, zone, "", new
        {
            proof = "nsec3",
            nsec3Iterations = 1,
            nsec3SaltLength = 4,
            dnskeyTtl = 7200,
        })).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(1, reparameterized.GetProperty("nsec3Iterations").GetInt32());

        // Right after signing the KSK is only published, so the DNSKEY TTL can't change yet.
        object newTtl = new { proof = "nsec3", nsec3Iterations = 1, nsec3SaltLength = 4, dnskeyTtl = 600 };
        (await Send(HttpMethod.Put, zone, "", newTtl)).Expect(HttpStatusCode.Conflict, "conflict");
        Assert.Equal(["dnskeyTtl", "proof"], RefusedFields(await Send(HttpMethod.Put, zone, "", new { })));

        JsonElement unsigned = (await Send(HttpMethod.Post, zone, "unsign")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("unsigned", unsigned.GetProperty("status").GetString());
        Assert.Empty(unsigned.GetProperty("keys").EnumerateArray());
        Assert.Equal(JsonValueKind.Null, unsigned.GetProperty("dnskeyTtl").ValueKind);
        Assert.DoesNotContain("DNSKEY", await TypesAsync(zone, "?dnssec=true"));
        (await Send(HttpMethod.Post, zone, "unsign")).Expect(HttpStatusCode.Conflict, "conflict");
        (await Send(HttpMethod.Put, zone, "", new { proof = "nsec", dnskeyTtl = 3600 }))
            .Expect(HttpStatusCode.Conflict, "conflict");
    }

    [Theory]
    [InlineData("ECDSAP256SHA256", null)]
    [InlineData("ECDSAP384SHA384", null)]
    [InlineData("ED25519", null)]
    [InlineData("ED448", null)]
    [InlineData("RSASHA256", 1024)]
    [InlineData("RSASHA512", 1024)]
    public async Task EachAlgorithm_Signs(string algorithm, int? keySize)
    {
        string zone = "sec-" + algorithm.ToLowerInvariant() + ".test";
        await CreatePrimaryAsync(_web, zone);

        JsonElement signed = (await Send(HttpMethod.Post, zone, "sign", new { algorithm, keySize }))
            .Expect(HttpStatusCode.OK).Json;

        Assert.Equal("nsec", signed.GetProperty("status").GetString());
        Assert.Equal(3600u, signed.GetProperty("dnskeyTtl").GetUInt32());
        foreach (JsonElement key in signed.GetProperty("keys").EnumerateArray())
        {
            Assert.Equal(algorithm, key.GetProperty("algorithm").GetString());
            Assert.Equal(keySize, key.GetProperty("keySize").ValueKind == JsonValueKind.Null
                ? null : key.GetProperty("keySize").GetInt32());
        }

        Assert.Equal(30, Key(signed, "zsk").GetProperty("rolloverDays").GetInt32());
    }

    /// <summary>A sign request, and the fields the 422 names.</summary>
    public static TheoryData<string, string> BadSigns => new()
    {
        { "{}", "algorithm" },
        { """{"algorithm":"RSASHA1"}""", "algorithm" },
        { """{"algorithm":"RSASHA256"}""", "keySize" },
        { """{"algorithm":"RSASHA256","keySize":512}""", "keySize" },
        { """{"algorithm":"ECDSAP256SHA256","keySize":2048}""", "keySize" },
        { """{"algorithm":"ECDSAP256SHA256","proof":"nsec5"}""", "proof" },
        { """{"algorithm":"ECDSAP256SHA256","proof":"nsec","nsec3Iterations":1}""", "nsec3Iterations" },
        { """{"algorithm":"ECDSAP256SHA256","proof":"nsec3","nsec3Iterations":51,"nsec3SaltLength":33}""",
            "nsec3Iterations,nsec3SaltLength" },
        { """{"algorithm":"ECDSAP256SHA256","zskRolloverDays":366}""", "zskRolloverDays" },
        { """{"algorithm":"ECDSAP256SHA256","dnskeyTtl":-1}""", "dnskeyTtl" },
        { """{"algorithm":"ECDSAP256SHA256","kskPem":"nope"}""", "kskPem" },
        {
            """
            {
              "algorithm": "ECDSAP384SHA384",
              "zskPem": "-----BEGIN EC PRIVATE KEY-----\nAAAA\n-----END EC PRIVATE KEY-----"
            }
            """,
            "zskPem"
        },
    };

    [Theory]
    [MemberData(nameof(BadSigns))]
    public async Task ABadSignRequest_IsRefusedUnderItsFields_AndLeavesTheZoneUnsigned(string body, string fields)
    {
        const string zone = "sec-bad-sign.test";
        if (Zones.GetAuthZoneInfo(zone) is null)
            await CreatePrimaryAsync(_web, zone);

        StringContent content = new(body, Encoding.UTF8, "application/json");
        V1Reply reply = await Send(HttpMethod.Post, zone, "sign", content);

        Assert.Equal(fields.Split(','), RefusedFields(reply));
        Assert.Equal(AuthZoneDnssecStatus.Unsigned, Info(zone).ApexZone.DnssecStatus);
    }

    [Fact]
    public async Task PemKeys_AreImported_AndTheDsViewGivesTheirDigests()
    {
        const string zone = "sec-pem.test";
        await CreatePrimaryAsync(_web, zone);
        (await Send(HttpMethod.Get, zone, "ds")).Expect(HttpStatusCode.Conflict, "conflict");

        string kskPem = NewEcdsaPem();
        DnssecPrivateKey expected =
            DnssecPrivateKey.Create(DnssecAlgorithm.ECDSAP256SHA256, DnssecPrivateKeyType.KeySigningKey, kskPem);

        JsonElement signed = (await Send(HttpMethod.Post, zone, "sign", new
        {
            algorithm = "ECDSAP256SHA256",
            kskPem,
            zskPem = NewEcdsaPem(),
        })).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(expected.KeyTag, Key(signed, "ksk").GetProperty("keyTag").GetInt32());

        JsonElement ds = Assert.Single((await Send(HttpMethod.Get, zone, "ds")).Expect(HttpStatusCode.OK).Json
            .GetProperty("items").EnumerateArray());
        Assert.Equal(expected.KeyTag, ds.GetProperty("keyTag").GetInt32());
        Assert.Equal("ECDSAP256SHA256", ds.GetProperty("algorithm").GetString());
        Assert.Equal("published", ds.GetProperty("state").GetString());
        Assert.False(ds.GetProperty("retiring").GetBoolean());
        Assert.Equal(expected.DnsKey.PublicKey.ToString(), ds.GetProperty("publicKey").GetString());

        JsonElement[] digests = [.. ds.GetProperty("digests").EnumerateArray()];
        Assert.Equal(["SHA256", "SHA384"], digests.Select(static item => item.GetProperty("digestType").GetString()));
        string sha256 = Convert.ToHexString(expected.DnsKey.CreateDS(zone, DnssecDigestType.SHA256).Digest);
        Assert.Equal(sha256, digests[0].GetProperty("digest").GetString());
        Assert.Equal(expected.KeyTag + " 13 2 " + sha256, digests[0].GetProperty("record").GetString());
        Assert.Equal(
            Convert.ToHexString(expected.DnsKey.CreateDS(zone, DnssecDigestType.SHA384).Digest),
            digests[1].GetProperty("digest").GetString()
        );

        string zskPem = NewEcdsaPem();
        DnssecPrivateKey added =
            DnssecPrivateKey.Create(DnssecAlgorithm.ECDSAP256SHA256, DnssecPrivateKeyType.ZoneSigningKey, zskPem);
        JsonElement key = (await Send(HttpMethod.Post, zone, "keys", new
        {
            type = "zsk",
            algorithm = "ECDSAP256SHA256",
            pem = zskPem,
        })).Expect(HttpStatusCode.Created).Json;
        Assert.Equal(added.KeyTag, key.GetProperty("keyTag").GetInt32());
        Assert.Equal("generated", key.GetProperty("state").GetString());
    }

    [Fact]
    public async Task Keys_AreAddedChangedPublishedAndDeleted()
    {
        const string zone = "sec-keys.test";
        await CreatePrimaryAsync(_web, zone);
        (await Send(HttpMethod.Post, zone, "keys", new { type = "zsk", algorithm = "ECDSAP256SHA256" }))
            .Expect(HttpStatusCode.Conflict, "conflict");
        JsonElement signed = (await Send(HttpMethod.Post, zone, "sign", new { algorithm = "ECDSAP256SHA256" })).Json;
        int kskTag = Key(signed, "ksk").GetProperty("keyTag").GetInt32();
        int zskTag = Key(signed, "zsk").GetProperty("keyTag").GetInt32();

        JsonElement first = (await Send(HttpMethod.Post, zone, "keys", new
        {
            type = "zsk",
            algorithm = "ECDSAP256SHA256",
            rolloverDays = 10,
        })).Expect(HttpStatusCode.Created).Json;
        Assert.Equal("generated", first.GetProperty("state").GetString());
        Assert.Equal(10, first.GetProperty("rolloverDays").GetInt32());
        string firstTag = Tag(first);

        JsonElement changed = (await Send(HttpMethod.Patch, zone, "keys/" + firstTag, new { rolloverDays = 20 }))
            .Expect(HttpStatusCode.OK).Json;
        Assert.Equal(20, changed.GetProperty("rolloverDays").GetInt32());
        V1Reply kskRollover = await Send(HttpMethod.Patch, zone, "keys/" + kskTag, new { rolloverDays = 5 });
        Assert.Equal(["rolloverDays"], RefusedFields(kskRollover));
        V1Reply tooLong = await Send(HttpMethod.Patch, zone, "keys/" + firstTag, new { rolloverDays = 366 });
        Assert.Equal(["rolloverDays"], RefusedFields(tooLong));

        (await Send(HttpMethod.Delete, zone, "keys/" + firstTag)).Expect(HttpStatusCode.NoContent);
        Assert.Null(State(Info(zone), firstTag));

        int secondTag = (await Send(HttpMethod.Post, zone, "keys", new { type = "zsk", algorithm = "ED25519" }))
            .Expect(HttpStatusCode.Created).Json.GetProperty("keyTag").GetInt32();
        JsonElement published = (await Send(HttpMethod.Post, zone, "keys/publish")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("published", Assert.Single(published.GetProperty("keys").EnumerateArray(),
            key => key.GetProperty("keyTag").GetInt32() == secondTag).GetProperty("state").GetString());
        Assert.Contains(Zones.GetRecords(zone, zone, DnsResourceRecordType.DNSKEY),
            record => ((DnsDNSKEYRecordData)record.RDATA).ComputedKeyTag == secondTag);

        (await Send(HttpMethod.Post, zone, "keys/publish")).Expect(HttpStatusCode.Conflict, "conflict");
        (await Send(HttpMethod.Delete, zone, "keys/" + secondTag)).Expect(HttpStatusCode.Conflict, "conflict");
        (await Send(HttpMethod.Post, zone, "keys/" + zskTag + "/activate")).Expect(HttpStatusCode.Conflict, "conflict");
        (await Send(HttpMethod.Post, zone, "keys/" + kskTag + "/activate")).Expect(HttpStatusCode.Conflict, "conflict");
        (await Send(HttpMethod.Post, zone, "keys/" + zskTag + "/retire")).Expect(HttpStatusCode.Conflict, "conflict");

        foreach (string missing in new[] { "99999", "abc", "-1" })
            (await Send(HttpMethod.Delete, zone, "keys/" + missing)).Expect(HttpStatusCode.NotFound, "not-found");

        Assert.Equal(["rolloverDays"], RefusedFields(await Send(HttpMethod.Post, zone, "keys",
            new { type = "ksk", algorithm = "ECDSAP256SHA256", rolloverDays = 3 })));
        Assert.Equal(["algorithm", "type"], RefusedFields(await Send(HttpMethod.Post, zone, "keys",
            new { type = "x", algorithm = "nope" })));
        Assert.Equal(["pem"], RefusedFields(await Send(HttpMethod.Post, zone, "keys",
            new { type = "zsk", algorithm = "ED25519", pem = NewEcdsaPem() })));
    }

    /// <summary>
    /// A KSK becomes ready and is activated by hand, the DNSKEY TTL changes once every key is ready or active, a ZSK
    /// rolls over to a successor, and a second KSK takes over so the first can retire.
    /// </summary>
    [Fact]
    public async Task KeysMoveThroughTheirStates_ThroughTheApi()
    {
        const string zone = "sec-lifecycle.test";
        await CreatePrimaryAsync(_web, zone);
        AuthZoneInfo info = Info(zone);
        info.Notify = AuthZoneNotify.None;
        await MakeTimersZeroAsync(zone);

        object sign = new { algorithm = "ECDSAP256SHA256", dnskeyTtl = 0 };
        JsonElement signed = (await Send(HttpMethod.Post, zone, "sign", sign)).Expect(HttpStatusCode.OK).Json;
        string ksk = Tag(Key(signed, "ksk"));
        string zsk = Tag(Key(signed, "zsk"));

        // The only active ZSK has no successor to hand over to.
        (await Send(HttpMethod.Post, zone, "keys/" + zsk + "/retire")).Expect(HttpStatusCode.Conflict, "conflict");

        await RunTimerUntilAsync(info, () => State(info, ksk) == DnssecPrivateKeyState.Ready, "the KSK to be ready");
        JsonElement activated = (await Send(HttpMethod.Post, zone, "keys/" + ksk + "/activate"))
            .Expect(HttpStatusCode.OK).Json;
        Assert.Equal("active", KeyTagged(activated, ksk).GetProperty("state").GetString());

        JsonElement ttl = (await Send(HttpMethod.Put, zone, "", new { proof = "nsec", dnskeyTtl = 60 }))
            .Expect(HttpStatusCode.OK).Json;
        Assert.Equal(60u, ttl.GetProperty("dnskeyTtl").GetUInt32());
        Assert.All(
            Zones.GetRecords(zone, zone, DnsResourceRecordType.DNSKEY),
            static record => Assert.Equal(60u, record.TTL)
        );

        // Back to zero, so the next state changes are due at once.
        (await Send(HttpMethod.Put, zone, "", new { proof = "nsec", dnskeyTtl = 0 })).Expect(HttpStatusCode.OK);

        JsonElement rolled = (await Send(HttpMethod.Post, zone, "keys/" + zsk + "/rollover"))
            .Expect(HttpStatusCode.OK).Json;
        Assert.True(KeyTagged(rolled, zsk).GetProperty("retiring").GetBoolean());
        string successor = Tag(Assert.Single(rolled.GetProperty("keys").EnumerateArray(),
            key => (key.GetProperty("type").GetString() == "zsk") && (Tag(key) != zsk)));
        Assert.Equal("published", KeyTagged(rolled, successor).GetProperty("state").GetString());
        (await Send(HttpMethod.Post, zone, "keys/" + zsk + "/rollover")).Expect(HttpStatusCode.Conflict, "conflict");

        await RunTimerUntilAsync(
            info,
            () => (State(info, successor) == DnssecPrivateKeyState.Active)
                && (State(info, zsk) is DnssecPrivateKeyState.Retired or null),
            "the successor ZSK to take over"
        );
        JsonElement afterZsk = (await Send(HttpMethod.Get, zone, "")).Json;
        Assert.Equal("active", KeyTagged(afterZsk, successor).GetProperty("state").GetString());

        object newKsk = new { type = "ksk", algorithm = "ECDSAP256SHA256" };
        string second = Tag((await Send(HttpMethod.Post, zone, "keys", newKsk)).Expect(HttpStatusCode.Created).Json);
        (await Send(HttpMethod.Post, zone, "keys/publish")).Expect(HttpStatusCode.OK);
        await RunTimerUntilAsync(
            info,
            () => State(info, second) == DnssecPrivateKeyState.Ready,
            "the second KSK to be ready"
        );
        (await Send(HttpMethod.Post, zone, "keys/" + second + "/activate")).Expect(HttpStatusCode.OK);

        JsonElement retired = (await Send(HttpMethod.Post, zone, "keys/" + ksk + "/retire"))
            .Expect(HttpStatusCode.OK).Json;
        Assert.Equal("retired", KeyTagged(retired, ksk).GetProperty("state").GetString());
        Assert.NotEqual(JsonValueKind.Null, KeyTagged(retired, ksk).GetProperty("nextStateAt").ValueKind);

        JsonElement ds = Assert.Single(
            (await Send(HttpMethod.Get, zone, "ds")).Json.GetProperty("items").EnumerateArray(),
            item => Tag(item) == second
        );
        Assert.Equal("active", ds.GetProperty("state").GetString());
    }

    [Fact]
    public async Task EveryDnssecChange_NeedsDeleteOnTheZone_AndOnlyPrimaryZonesSign()
    {
        const string zone = "sec-grants.test";
        await CreatePrimaryAsync(_web, zone);
        string editor = await UserSessionAsync(_web, "sec-editor", PermissionFlag.ViewModifyDelete);
        GrantZone(_web, zone, "sec-editor", PermissionFlag.ViewModify);
        object sign = new { algorithm = "ECDSAP256SHA256" };

        const string dnssec = "zones/" + zone + "/dnssec";

        (await _web.V1Async(HttpMethod.Get, dnssec, session: editor)).Expect(HttpStatusCode.OK);
        AssertForbidden(await _web.V1Async(HttpMethod.Post, dnssec + "/sign", sign, editor), "delete", zone);

        (await Send(HttpMethod.Post, zone, "sign", sign)).Expect(HttpStatusCode.OK);
        (await _web.V1Async(HttpMethod.Get, dnssec + "/ds", session: editor)).Expect(HttpStatusCode.OK);
        foreach ((HttpMethod method, string path, object? body) in new (HttpMethod, string, object?)[]
        {
            (HttpMethod.Post, "/unsign", null),
            (HttpMethod.Put, "", new { proof = "nsec", dnskeyTtl = 3600 }),
            (HttpMethod.Post, "/keys", new { type = "zsk", algorithm = "ECDSAP256SHA256" }),
            (HttpMethod.Post, "/keys/publish", null),
        })
        {
            AssertForbidden(await _web.V1Async(method, dnssec + path, body, editor), "delete", zone);
        }

        V1Reply missing = await _web.V1Async(HttpMethod.Get, "zones/no-such.test/dnssec", session: editor);
        AssertForbidden(missing, "view", "no-such.test");

        (await AsAdminAsync(_web, HttpMethod.Post, "zones", new
        {
            name = "sec-forwarder.test",
            type = "forwarder",
            forwarder = new { address = "this-server" },
        })).Expect(HttpStatusCode.Created);
        (await Send(HttpMethod.Post, "sec-forwarder.test", "sign", sign)).Expect(HttpStatusCode.Conflict, "conflict");
        JsonElement forwarder = (await Send(HttpMethod.Get, "sec-forwarder.test", "")).Json;
        Assert.Equal("unsigned", forwarder.GetProperty("status").GetString());
    }

    /// <summary>Makes the SOA timers and every TTL zero through the API, so key changes are due at once.</summary>
    private async Task MakeTimersZeroAsync(string zone)
    {
        JsonElement soa = Assert.Single(await ItemsAsync(zone, "?type=SOA"));
        JsonElement soaData = soa.GetProperty("data");
        string zeroTimers = JsonSerializer.Serialize(new
        {
            primaryNameServer = soaData.GetProperty("primaryNameServer").GetString(),
            responsiblePerson = soaData.GetProperty("responsiblePerson").GetString(),
            serial = soaData.GetProperty("serial").GetUInt32(),
            refresh = 0,
            retry = 0,
            expire = 604800,
            minimum = 0,
        });
        (await AsAdminAsync(_web, HttpMethod.Put, "zones/" + zone + "/records/" + soa.GetProperty("id").GetString(),
            ZoneRecordTests.Body("@", "SOA", zeroTimers, ttl: 0))).Expect(HttpStatusCode.OK);

        JsonElement ns = Assert.Single(await ItemsAsync(zone, "?type=NS"));
        (await AsAdminAsync(_web, HttpMethod.Put, "zones/" + zone + "/records/" + ns.GetProperty("id").GetString(),
            ZoneRecordTests.Body("@", "NS", ns.GetProperty("data").GetRawText(), ttl: 0))).Expect(HttpStatusCode.OK);

        await RecordAsync(zone, "host", "A", """{"address":"192.0.2.1"}""", ttl: 0);
    }

    /// <summary>Runs the DNSSEC timer, then waits for the condition, since the callback runs in the background.</summary>
    private static async Task RunTimerUntilAsync(AuthZoneInfo info, Func<bool> condition, string what)
    {
        DnssecSigningTests.RunDnssecTimer(info);
        await DnsRequest.WaitUntilAsync(condition, what, TimerPass);
    }

    private Task<V1Reply> Send(HttpMethod method, string zone, string path, object? body = null) =>
        AsAdminAsync(_web, method, "zones/" + zone + "/dnssec" + (path.Length == 0 ? "" : "/" + path), body);

    private async Task RecordAsync(string zone, string name, string type, string data, long ttl = 300)
    {
        JsonObject body = ZoneRecordTests.Body(name, type, data, ttl);
        (await AsAdminAsync(_web, HttpMethod.Post, "zones/" + zone + "/records", body)).Expect(HttpStatusCode.Created);
    }

    private async Task<List<JsonElement>> ItemsAsync(string zone, string query)
    {
        V1Reply reply = await AsAdminAsync(_web, HttpMethod.Get, "zones/" + zone + "/records" + query);
        return [.. reply.Expect(HttpStatusCode.OK).Json.GetProperty("items").EnumerateArray()];
    }

    private async Task<HashSet<string>> TypesAsync(string zone, string query) =>
        [.. (await ItemsAsync(zone, query)).Select(static item => item.GetProperty("type").GetString() ?? "")];

    private AuthZoneInfo Info(string zone) =>
        Zones.GetAuthZoneInfo(zone) ?? throw new InvalidOperationException("No zone " + zone + ".");

    private static DnssecPrivateKeyState? State(AuthZoneInfo info, string keyTag) =>
        info.DnssecPrivateKeys
            .FirstOrDefault(key => key.KeyTag.ToString(CultureInfo.InvariantCulture) == keyTag)?.State;

    private static JsonElement Key(JsonElement dnssec, string type) =>
        Assert.Single(dnssec.GetProperty("keys").EnumerateArray(), key => key.GetProperty("type").GetString() == type);

    private static JsonElement KeyTagged(JsonElement dnssec, string keyTag) =>
        Assert.Single(dnssec.GetProperty("keys").EnumerateArray(), key => Tag(key) == keyTag);

    private static string Tag(JsonElement key) =>
        key.GetProperty("keyTag").GetInt32().ToString(CultureInfo.InvariantCulture);

    /// <summary>A new P-256 private key in PEM, made in memory with no certificate.</summary>
    private static string NewEcdsaPem()
    {
        using ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        return key.ExportECPrivateKeyPem();
    }
}
