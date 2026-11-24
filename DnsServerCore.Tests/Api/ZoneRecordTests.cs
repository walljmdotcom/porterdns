using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using DnsServerCore.Auth;
using DnsServerCore.Dns.ResourceRecords;
using DnsServerCore.Dns.ZoneManagers;
using DnsServerCore.Dns.Zones;
using DnsServerCore.Tests.Auth;
using DnsServerCore.Tests.EndToEnd;
using DnsServerCore.Tests.Zones;
using TechnitiumLibrary.Net;
using TechnitiumLibrary.Net.Dns;
using TechnitiumLibrary.Net.Dns.ResourceRecords;
using Xunit;
using static DnsServerCore.Tests.Api.ZoneCalls;

namespace DnsServerCore.Tests.Api;

/// <summary>
/// /api/v1/zones/{name}/records: each record type added, read back, changed, and deleted, with its data's
/// validation, the record metadata, name rules, the SOA, paging, and per-zone grants.
/// </summary>
public sealed class ZoneRecordTests : IClassFixture<RunningWebService>
{
    private const string Digest32 = "0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF";

    private readonly WebServiceHarness _web;

    public ZoneRecordTests(RunningWebService running)
    {
        _web = running.Harness;
    }

    private AuthZoneManager Zones => _web.DnsServer.AuthZoneManager;

    /// <summary>
    /// Type, record name, data to add, the data read back (null when the same), data to change it to, and the data
    /// read back after (null when the same).
    /// </summary>
    public static TheoryData<string, string, string, string?, string, string?> EveryType => new()
    {
        { "A", "host", """{"address":"192.0.2.1"}""", null, """{"address":"192.0.2.2"}""", null },
        {
            "AAAA", "host", """{"address":"2001:DB8::1"}""", """{"address":"2001:db8::1"}""",
            """{"address":"fd00::2"}""", null
        },
        {
            "NS", "sub", """{"nameServer":"NS1.Sub.every-ns.test.","glue":["192.0.2.53","2001:db8::53"]}""",
            """{"nameServer":"ns1.sub.every-ns.test","glue":["192.0.2.53","2001:db8::53"]}""",
            """{"nameServer":"ns2.example","glue":null}""", """{"nameServer":"ns2.example","glue":[]}"""
        },
        { "CNAME", "alias", """{"target":"Target.Example."}""", """{"target":"target.example"}""",
            """{"target":"other.example"}""", null },
        { "DNAME", "moved", """{"target":"elsewhere.example"}""", null, """{"target":"there.example"}""", null },
        { "ANAME", "flat", """{"target":"cdn.example"}""", null, """{"target":"cdn2.example"}""", null },
        { "PTR", "10", """{"target":"host.example"}""", null, """{"target":"printer.example"}""", null },
        {
            "MX", "@", """{"preference":10,"exchange":"mx1.example"}""", null,
            """{"preference":0,"exchange":"."}""", null
        },
        {
            "TXT", "text", """{"strings":["v=spf1 -all"]}""", null, """{"strings":["one","two","héllo"]}""", null
        },
        {
            "RP", "@", """{"mailbox":"admin@example","txtDomain":"info.example"}""", null,
            """{"mailbox":".","txtDomain":"."}""", null
        },
        {
            "SRV", "_sip._tcp", """{"priority":1,"weight":5,"port":5060,"target":"sip.example"}""", null,
            """{"priority":2,"weight":0,"port":5061,"target":"."}""", null
        },
        {
            "NAPTR", "@",
            """
            {
              "order": 100, "preference": 10, "flags": "S", "services": "SIP+D2U", "regexp": "",
              "replacement": "_sip._udp.example"
            }
            """,
            null,
            """
            {
              "order": 200, "preference": 5, "flags": "U", "services": "E2U+sip",
              "regexp": "!^.*$!sip:info@example!", "replacement": "."
            }
            """,
            null
        },
        {
            "DS", "child",
            $$"""
            {
              "keyTag": 12345, "algorithm": "ECDSAP256SHA256", "digestType": "SHA256",
              "digest": "{{Digest32.ToLowerInvariant()}}"
            }
            """,
            $$"""{"keyTag":12345,"algorithm":"ECDSAP256SHA256","digestType":"SHA256","digest":"{{Digest32}}"}""",
            $$"""{"keyTag":7,"algorithm":"RSASHA256","digestType":"SHA1","digest":"{{Digest32[..40]}}"}""",
            null
        },
        {
            "SSHFP", "host",
            $$"""{"algorithm":"ed25519","fingerprintType":"sha256","fingerprint":"{{Digest32}}"}""",
            $$"""{"algorithm":"Ed25519","fingerprintType":"SHA256","fingerprint":"{{Digest32}}"}""",
            $$"""{"algorithm":"RSA","fingerprintType":"SHA1","fingerprint":"{{Digest32[..40]}}"}""",
            null
        },
        {
            "TLSA", "_443._tcp",
            $$"""
            {"certificateUsage":"dane-ee","selector":"spki","matchingType":"sha2-256","associationData":"{{Digest32}}"}
            """,
            $$"""
            {"certificateUsage":"DANE-EE","selector":"SPKI","matchingType":"SHA2-256","associationData":"{{Digest32}}"}
            """,
            """{"certificateUsage":"PKIX-TA","selector":"Cert","matchingType":"Full","associationData":"ABCD"}""",
            null
        },
        {
            "SVCB", "_dns", """{"priority":1,"target":"dns.example","params":{"alpn":"dot","port":"853"}}""",
            """
            {
              "priority": 1, "target": "dns.example", "params": { "alpn": "dot", "port": "853" },
              "autoIpv4Hint": false, "autoIpv6Hint": false
            }
            """,
            """{"priority":0,"target":"other.example"}""",
            """{"priority":0,"target":"other.example","params":{},"autoIpv4Hint":false,"autoIpv6Hint":false}"""
        },
        {
            "HTTPS", "@", """{"priority":1,"target":".","params":{"alpn":"h2,h3","no-default-alpn":""}}""",
            """
            {
              "priority": 1, "target": ".", "params": { "alpn": "h2,h3", "no-default-alpn": "" },
              "autoIpv4Hint": false, "autoIpv6Hint": false
            }
            """,
            """{"priority":2,"target":"web.example","params":{"ipv4hint":"192.0.2.9","key65333":"AB:CD"}}""",
            """
            {
              "priority": 2, "target": "web.example", "params": { "ipv4hint": "192.0.2.9", "key65333": "AB:CD" },
              "autoIpv4Hint": false, "autoIpv6Hint": false
            }
            """
        },
        {
            "URI", "_http._tcp", """{"priority":10,"weight":1,"uri":"https://home.test/"}""", null,
            """{"priority":20,"weight":2,"uri":"ftp://files.test/pub"}""", null
        },
        {
            "CAA", "@", """{"flags":0,"tag":"issue","value":"ca.example"}""", null,
            """{"flags":128,"tag":"iodef","value":"mailto:security@home.test"}""", null
        },
        { "HINFO", "host", """{"cpu":"x86","os":"linux"}""", null, """{"cpu":"arm64","os":""}""", null },
        { "APL", "@", """{"rdataHex":"00011002c0a8"}""", """{"rdataHex":"00011002C0A8"}""",
            """{"rdataHex":"000118030A0000"}""", """{"rdataHex":"000118030A0000"}""" },
        { "TYPE65400", "opaque", """{"rdataHex":"DE:AD:BE:EF"}""", """{"rdataHex":"DEADBEEF"}""",
            """{"rdataHex":""}""", null },
    };

    [Theory]
    [MemberData(nameof(EveryType))]
    public async Task EveryType_IsAddedReadChangedAndDeleted_AndEachChangeBumpsTheSerialOnce(
        string type,
        string name,
        string data,
        string? readBack,
        string changed,
        string? changedReadBack
    )
    {
        string zone = "every-" + type.ToLowerInvariant() + ".test";
        await CreatePrimaryAsync(_web, zone);
        uint serial = Serial(zone);

        JsonElement added = (await Send(HttpMethod.Post, zone, Body(name, type, data)))
            .Expect(HttpStatusCode.Created).Json;
        Assert.Equal(
            ["id", "name", "type", "ttl", "data", "enabled", "comment", "expirySeconds", "lastModifiedAt"],
            added.EnumerateObject().Select(static field => field.Name)
        );
        Assert.Equal(name, added.GetProperty("name").GetString());
        Assert.Equal(type, added.GetProperty("type").GetString());
        Assert.Equal(300u, added.GetProperty("ttl").GetUInt32());
        AssertJson(readBack ?? data, added.GetProperty("data"));
        Assert.True(added.GetProperty("enabled").GetBoolean());
        Assert.Equal(JsonValueKind.Null, added.GetProperty("comment").ValueKind);
        Assert.Equal(JsonValueKind.Null, added.GetProperty("expirySeconds").ValueKind);
        Assert.NotEqual(JsonValueKind.Null, added.GetProperty("lastModifiedAt").ValueKind);
        Assert.Equal(serial + 1, Serial(zone));

        string id = added.GetProperty("id").GetString() ?? "";
        string filter = "?name=" + Uri.EscapeDataString(name) + "&type=" + type;
        JsonElement listed = Assert.Single(await ItemsAsync(zone, filter));
        Assert.Equal(added.GetRawText(), listed.GetRawText());

        JsonElement replaced = (await Send(HttpMethod.Put, zone + "/records/" + id, Body(name, type, changed)))
            .Expect(HttpStatusCode.OK).Json;
        AssertJson(changedReadBack ?? changed, replaced.GetProperty("data"));
        string newId = replaced.GetProperty("id").GetString() ?? "";
        Assert.NotEqual(id, newId);
        Assert.Equal(serial + 2, Serial(zone));

        // The old ID names data that is gone.
        (await Send(HttpMethod.Put, zone + "/records/" + id, Body(name, type, changed)))
            .Expect(HttpStatusCode.Conflict, "conflict");

        (await Send(HttpMethod.Delete, zone + "/records/" + newId)).Expect(HttpStatusCode.NoContent);
        Assert.Empty(await ItemsAsync(zone, filter));
        Assert.Equal(serial + 3, Serial(zone));
        (await Send(HttpMethod.Delete, zone + "/records/" + newId)).Expect(HttpStatusCode.NotFound, "not-found");
    }

    [Fact]
    public async Task AnAddedRecord_IsWhatTheZoneAnswers()
    {
        const string zone = "rec-answers.test";
        await CreatePrimaryAsync(_web, zone);

        await AddAsync(zone, "printer", "A", """{"address":"192.0.2.30"}""");
        await AddAsync(zone, "@", "MX", """{"preference":10,"exchange":"mail.rec-answers.test"}""");

        DnsARecordData a = (DnsARecordData)Assert.Single(
            Zones.GetRecords(zone, "printer." + zone, DnsResourceRecordType.A)
        ).RDATA;
        Assert.Equal(IPAddress.Parse("192.0.2.30"), a.Address);
        DnsMXRecordData mx = (DnsMXRecordData)Single(zone, "@", DnsResourceRecordType.MX).RDATA;
        Assert.Equal("mail.rec-answers.test", mx.Exchange);
    }

    [Fact]
    public async Task TextOver255Bytes_IsStoredAsSeveralStrings_NeverSplittingACharacter()
    {
        const string zone = "rec-long-text.test";
        await CreatePrimaryAsync(_web, zone);
        string text = new string('a', 254) + "é" + new string('b', 300);

        string data = JsonSerializer.Serialize(new { strings = new[] { text } });
        JsonElement added = await AddAsync(zone, "dkim", "TXT", data);

        string[] strings = Strings(added.GetProperty("data").GetProperty("strings"));
        Assert.Equal(text, string.Concat(strings));
        Assert.Equal([254, 255, 47], strings.Select(static part => Encoding.UTF8.GetByteCount(part)));
    }

    [Fact]
    public async Task ARecordWithoutTtl_GetsTheServerDefaultForItsType()
    {
        const string zone = "rec-default-ttl.test";
        await CreatePrimaryAsync(_web, zone);

        JsonElement a = await AddAsync(zone, "host", "A", """{"address":"192.0.2.1"}""", ttl: null);
        JsonElement ns = await AddAsync(zone, "sub", "NS", """{"nameServer":"ns.example"}""", ttl: null);

        Assert.Equal(Zones.DefaultRecordTtl, a.GetProperty("ttl").GetUInt32());
        Assert.Equal(Zones.DefaultNsRecordTtl, ns.GetProperty("ttl").GetUInt32());
    }

    /// <summary>Type, data, and the field the 422 names.</summary>
    public static TheoryData<string, string, string> BadData => new()
    {
        { "A", """{"address":"300.1.1.1"}""", "data.address" },
        { "A", """{"address":"fd00::1"}""", "data.address" },
        { "A", """{}""", "data.address" },
        { "A", """{"address":5}""", "data.address" },
        { "A", "\"192.0.2.1\"", "data" },
        { "AAAA", """{"address":"192.0.2.1"}""", "data.address" },
        { "NS", """{"nameServer":"bad name!"}""", "data.nameServer" },
        { "NS", """{"nameServer":"ns.example","glue":["nope"]}""", "data.glue" },
        { "CNAME", """{"target":""}""", "data.target" },
        { "CNAME", """{"target":"."}""", "data.target" },
        { "CNAME", """{"target":"item.rec-bad.test"}""", "data.target" },
        { "DNAME", """{"target":"below.item.rec-bad.test"}""", "data.target" },
        { "MX", """{"preference":70000,"exchange":"mx.example"}""", "data.preference" },
        { "MX", """{"preference":-1,"exchange":"mx.example"}""", "data.preference" },
        { "MX", """{"exchange":"mx.example"}""", "data.preference" },
        { "TXT", """{"strings":[]}""", "data.strings" },
        { "TXT", """{}""", "data.strings" },
        { "TXT", """{"strings":[null]}""", "data.strings" },
        { "RP", """{"mailbox":"bad!","txtDomain":"."}""", "data.mailbox" },
        { "SRV", """{"priority":1,"weight":1,"port":"x","target":"t.example"}""", "data.port" },
        { "SRV", """{"priority":1,"weight":1,"port":70000,"target":"t.example"}""", "data.port" },
        {
            "NAPTR",
            $$"""{"order":1,"preference":1,"flags":"{{new string('f', 256)}}","replacement":"."}""",
            "data.flags"
        },
        {
            "DS",
            $$"""{"keyTag":1,"algorithm":"nope","digestType":"SHA256","digest":"{{Digest32}}"}""",
            "data.algorithm"
        },
        { "DS", """{"keyTag":1,"algorithm":"RSASHA256","digestType":"SHA256","digest":"ABCD"}""", "data.digest" },
        { "DS", """{"keyTag":1,"algorithm":"RSASHA256","digestType":"SHA256","digest":"not hex"}""", "data.digest" },
        {
            "DS",
            $$"""{"keyTag":1,"algorithm":"RSASHA256","digestType":"MD5","digest":"{{Digest32}}"}""",
            "data.digestType"
        },
        {
            "SSHFP",
            $$"""{"algorithm":"RSA","fingerprintType":"MD5","fingerprint":"{{Digest32}}"}""",
            "data.fingerprintType"
        },
        { "SSHFP", """{"algorithm":"RSA","fingerprintType":"SHA256","fingerprint":"ABCD"}""", "data.fingerprint" },
        {
            "TLSA",
            """{"certificateUsage":"DANE-EE","selector":"SPKI","matchingType":"PrivMatch","associationData":"AB"}""",
            "data.matchingType"
        },
        {
            "TLSA",
            """{"certificateUsage":"DANE-EE","selector":"SPKI","matchingType":"SHA2-256","associationData":"ABCD"}""",
            "data.associationData"
        },
        {
            "TLSA",
            """
            {
              "certificateUsage": "DANE-EE", "selector": "SPKI", "matchingType": "Full",
              "associationData": "-----BEGIN CERTIFICATE-----\nnope\n-----END CERTIFICATE-----"
            }
            """,
            "data.associationData"
        },
        { "SVCB", """{"priority":0,"target":"x.example","params":{"alpn":"h2"}}""", "data.params" },
        { "SVCB", """{"priority":1,"target":"x.example","params":{"bogus":"1"}}""", "data.params.bogus" },
        { "SVCB", """{"priority":1,"target":"x.example","params":{"port":"notaport"}}""", "data.params.port" },
        { "HTTPS", """{"priority":1,"target":"x.example","params":{"no-default-alpn":"h2"}}""",
            "data.params.no-default-alpn" },
        { "URI", """{"priority":1,"weight":1,"uri":"not a uri"}""", "data.uri" },
        { "CAA", """{"flags":0,"tag":"is sue","value":"x"}""", "data.tag" },
        { "CAA", """{"flags":256,"tag":"issue","value":"x"}""", "data.flags" },
        { "HINFO", $$"""{"cpu":"{{new string('c', 256)}}","os":""}""", "data.cpu" },
        { "TYPE65400", """{"rdataHex":"XYZ"}""", "data.rdataHex" },
        { "APL", """{"rdataHex":"FF"}""", "data.rdataHex" },
    };

    [Theory]
    [MemberData(nameof(BadData))]
    public async Task BadDataForEachType_IsRefusedUnderItsField_AndChangesNothing(
        string type,
        string data,
        string field
    )
    {
        const string zone = "rec-bad.test";
        if (Zones.GetAuthZoneInfo(zone) is null)
            await CreatePrimaryAsync(_web, zone);

        uint serial = Serial(zone);
        V1Reply reply = await Send(HttpMethod.Post, zone, Body("item", type, data));

        Assert.Equal([field], RefusedFields(reply));
        Assert.Equal(serial, Serial(zone));
    }

    /// <summary>A request body, and the fields the 422 names.</summary>
    public static TheoryData<string, string> BadFields => new()
    {
        { """{"type":"A","data":{"address":"192.0.2.1"}}""", "name" },
        { """{"name":"x","data":{"address":"192.0.2.1"}}""", "type" },
        { """{"name":"x","type":"BOGUS","data":{}}""", "type" },
        { """{"name":"x","type":"A"}""", "data" },
        { """{"name":"other.test.","type":"A","data":{"address":"192.0.2.1"}}""", "name" },
        { """{"name":"bad name","type":"A","data":{"address":"192.0.2.1"}}""", "name" },
        { """{"name":"x","type":"A","ttl":-1,"data":{"address":"192.0.2.1"}}""", "ttl" },
        { """{"name":"x","type":"A","ttl":2147483648,"data":{"address":"192.0.2.1"}}""", "ttl" },
        { """{"name":"x","type":"A","ttl":1000000,"data":{"address":"192.0.2.1"}}""", "ttl" },
        {
            $$$"""{"name":"x","type":"A","comment":"{{{new string('é', 128)}}}","data":{"address":"192.0.2.1"}}""",
            "comment"
        },
        { """{"name":"x","type":"A","expirySeconds":0,"data":{"address":"192.0.2.1"}}""", "expirySeconds" },
        { """{"name":"x","type":"RRSIG","data":{"rdataHex":""}}""", "type" },
        { """{"name":"x","type":"NSEC3PARAM","data":{"rdataHex":""}}""", "type" },
        { """{"name":"@","type":"SOA","data":{}}""", "type" },
        { """{"name":"x","type":"FWD","data":{"address":"192.0.2.1"}}""", "type" },
        { """{"name":"x","type":"OPT","data":{"rdataHex":""}}""", "type" },
        { """{"name":"x","type":"AXFR","data":{"rdataHex":""}}""", "type" },
        { """{"name":"@","type":"CNAME","data":{"target":"x.example"}}""", "name" },
        {
            $$"""
            {
              "name": "@", "type": "DS",
              "data": { "keyTag": 1, "algorithm": "RSASHA256", "digestType": "SHA256", "digest": "{{Digest32}}" }
            }
            """,
            "name"
        },
        { """{"name":"","type":"A","ttl":-5,"data":{"address":"x"}}""", "data.address,name,ttl" },
    };

    [Theory]
    [MemberData(nameof(BadFields))]
    public async Task ABadRecord_IsRefusedUnderEveryFieldAtFault(string body, string fields)
    {
        const string zone = "rec-fields.test";
        if (Zones.GetAuthZoneInfo(zone) is null)
            await CreatePrimaryAsync(_web, zone);

        V1Reply reply = await Send(HttpMethod.Post, zone, new StringContent(body, Encoding.UTF8, "application/json"));

        Assert.Equal(fields.Split(','), RefusedFields(reply));
    }

    [Fact]
    public async Task ACommentOf255Bytes_IsKept()
    {
        const string zone = "rec-comment.test";
        await CreatePrimaryAsync(_web, zone);
        string comment = string.Concat(Enumerable.Repeat("é", 127)) + "x";

        JsonObject body = Body("host", "A", """{"address":"192.0.2.1"}""");
        body["comment"] = comment;
        JsonElement added = (await Send(HttpMethod.Post, zone, body)).Expect(HttpStatusCode.Created).Json;

        Assert.Equal(comment, added.GetProperty("comment").GetString());
    }

    [Fact]
    public async Task ACname_CantShareANameWithOtherRecords_AndANameHoldsOne()
    {
        const string zone = "rec-cname.test";
        await CreatePrimaryAsync(_web, zone);
        await AddAsync(zone, "both", "A", """{"address":"192.0.2.1"}""");
        await AddAsync(zone, "alias", "CNAME", """{"target":"target.example"}""");

        V1Reply beside = await Send(HttpMethod.Post, zone, Body("both", "CNAME", """{"target":"x.example"}"""));
        Assert.Equal(["name"], RefusedFields(beside));
        Assert.Equal(["This name has other records, so it can't hold a CNAME."], Messages(beside, "name"));

        V1Reply under = await Send(HttpMethod.Post, zone, Body("alias", "A", """{"address":"192.0.2.2"}"""));
        Assert.Equal(["name"], RefusedFields(under));

        (await Send(HttpMethod.Post, zone, Body("alias", "CNAME", """{"target":"y.example"}""")))
            .Expect(HttpStatusCode.Conflict, "conflict");
        (await Send(HttpMethod.Post, zone, Body("both", "A", """{"address":"192.0.2.1"}""")))
            .Expect(HttpStatusCode.Conflict, "conflict");

        // Renaming the A onto the CNAME's name is refused too, and leaves the A where it was.
        string id = IdOf(Assert.Single(await ItemsAsync(zone, "?name=both")));
        JsonObject onto = Body("alias", "A", """{"address":"192.0.2.1"}""");
        Assert.Equal(["name"], RefusedFields(await Send(HttpMethod.Put, zone + "/records/" + id, onto)));
        Assert.Single(Zones.GetRecords(zone, "both." + zone, DnsResourceRecordType.A));
    }

    [Fact]
    public async Task APut_CanRenameARecord_ButNotChangeItsType()
    {
        const string zone = "rec-rename.test";
        await CreatePrimaryAsync(_web, zone);
        string id = IdOf(await AddAsync(zone, "old", "A", """{"address":"192.0.2.1"}"""));
        string path = zone + "/records/" + id;

        V1Reply retyped = await Send(HttpMethod.Put, path, Body("old", "AAAA", """{"address":"::1"}"""));
        Assert.Equal(["type"], RefusedFields(retyped));

        // A name ending in a dot is taken in full, and new. is outside the zone.
        V1Reply outside = await Send(HttpMethod.Put, path, Body("new.", "A", """{"address":"192.0.2.1"}"""));
        Assert.Equal(["name"], RefusedFields(outside));

        JsonObject renamed = Body("new", "A", """{"address":"192.0.2.1"}""", ttl: 600);
        JsonElement moved = (await Send(HttpMethod.Put, path, renamed)).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("new", moved.GetProperty("name").GetString());
        Assert.Equal(600u, moved.GetProperty("ttl").GetUInt32());
        Assert.Empty(await ItemsAsync(zone, "?name=old"));
        Assert.Single(Zones.GetRecords(zone, "new." + zone, DnsResourceRecordType.A));
    }

    [Fact]
    public async Task TheRecordMetadata_IsKept_AndAPatchTurnsARecordOnAndSetsItsComment()
    {
        const string zone = "rec-metadata.test";
        await CreatePrimaryAsync(_web, zone);
        JsonObject body = Body("printer", "A", """{"address":"192.0.2.40"}""");
        body["enabled"] = false;
        body["comment"] = "on the landing";
        body["expirySeconds"] = 86400;

        JsonElement added = (await Send(HttpMethod.Post, zone, body)).Expect(HttpStatusCode.Created).Json;
        Assert.False(added.GetProperty("enabled").GetBoolean());
        Assert.Equal("on the landing", added.GetProperty("comment").GetString());
        Assert.Equal(86400u, added.GetProperty("expirySeconds").GetUInt32());
        GenericRecordInfo info = Single(zone, "printer", DnsResourceRecordType.A).GetAuthGenericRecordInfo();
        Assert.True(info.Disabled);
        Assert.Equal(86400u, info.ExpiryTtl);

        string id = added.GetProperty("id").GetString() ?? "";
        uint serial = Serial(zone);
        JsonElement patched = (await Send(HttpMethod.Patch, zone + "/records/" + id,
            new { enabled = true, comment = (string?)null })).Expect(HttpStatusCode.OK).Json;

        Assert.Equal(id, patched.GetProperty("id").GetString());
        Assert.True(patched.GetProperty("enabled").GetBoolean());
        Assert.Equal(JsonValueKind.Null, patched.GetProperty("comment").ValueKind);
        Assert.Equal(86400u, patched.GetProperty("expirySeconds").GetUInt32());
        Assert.False(Single(zone, "printer", DnsResourceRecordType.A).GetAuthGenericRecordInfo().Disabled);
        Assert.Equal(serial + 1, Serial(zone));

        JsonElement commented = (await Send(HttpMethod.Patch, zone + "/records/" + id, new { comment = "kept" }))
            .Expect(HttpStatusCode.OK).Json;
        Assert.True(commented.GetProperty("enabled").GetBoolean());
        Assert.Equal("kept", commented.GetProperty("comment").GetString());

        V1Reply notBoolean = await Send(HttpMethod.Patch, zone + "/records/" + id, new { enabled = "no" });
        Assert.Equal(["enabled"], RefusedFields(notBoolean));
        (await Send(HttpMethod.Patch, zone + "/records/not-an-id", new { enabled = true }))
            .Expect(HttpStatusCode.NotFound, "not-found");
    }

    [Fact]
    public async Task TheSoa_IsChangedByPut_TakingAHigherSerialAndOtherwiseCountingUp()
    {
        const string zone = "rec-soa.test";
        await CreatePrimaryAsync(_web, zone);
        JsonElement soa = Assert.Single(await ItemsAsync(zone, "?type=SOA"));
        string id = IdOf(soa);
        Assert.Equal("@", soa.GetProperty("name").GetString());
        JsonElement data = soa.GetProperty("data");
        uint serial = data.GetProperty("serial").GetUInt32();
        Assert.False(data.GetProperty("serialDateScheme").GetBoolean());

        JsonElement raised = (await Send(HttpMethod.Put, zone + "/records/" + id,
            Soa(serial + 1000, refresh: 7200, ttl: 600, responsible: "admin@rec-soa.test")))
            .Expect(HttpStatusCode.OK).Json;
        Assert.Equal(serial + 1000, Serial(zone));
        Assert.Equal(serial + 1000, raised.GetProperty("data").GetProperty("serial").GetUInt32());
        Assert.Equal(7200u, raised.GetProperty("data").GetProperty("refresh").GetUInt32());
        Assert.Equal("admin@rec-soa.test", raised.GetProperty("data").GetProperty("responsiblePerson").GetString());
        Assert.Equal(600u, raised.GetProperty("ttl").GetUInt32());

        (await Send(HttpMethod.Put, zone + "/records/" + IdOf(raised), Soa(5, refresh: 7200, ttl: 600)))
            .Expect(HttpStatusCode.OK);
        Assert.Equal(serial + 1001, Serial(zone));

        // A record change counts up once.
        await AddAsync(zone, "host", "A", """{"address":"192.0.2.1"}""");
        Assert.Equal(serial + 1002, Serial(zone));

        string current = IdOf(Assert.Single(await ItemsAsync(zone, "?type=SOA")));
        Assert.Equal(["data.retry"], RefusedFields(await Send(HttpMethod.Put, zone + "/records/" + current,
            Soa(1, refresh: 100, retry: 200))));
        Assert.Equal(["ttl"], RefusedFields(await Send(HttpMethod.Put, zone + "/records/" + current,
            Soa(1, expire: 3600, ttl: 7200))));
        Assert.Equal(["data.responsiblePerson"], RefusedFields(await Send(HttpMethod.Put, zone + "/records/" + current,
            Soa(1, responsible: "not an address"))));
        Assert.Equal(["name"], RefusedFields(await Send(HttpMethod.Put, zone + "/records/" + current,
            Soa(1, name: "sub"))));
        Assert.Equal(["enabled"], RefusedFields(await Send(HttpMethod.Patch, zone + "/records/" + current,
            new { enabled = false })));
        (await Send(HttpMethod.Delete, zone + "/records/" + current)).Expect(HttpStatusCode.Conflict, "conflict");

        JsonElement dated = (await Send(HttpMethod.Put, zone + "/records/" + current, Soa(1, dateScheme: true)))
            .Expect(HttpStatusCode.OK).Json;
        Assert.True(dated.GetProperty("data").GetProperty("serialDateScheme").GetBoolean());
        Assert.True(Single(zone, "@", DnsResourceRecordType.SOA).GetAuthSOARecordInfo().UseSoaSerialDateScheme);
    }

    [Fact]
    public async Task Records_PageInCanonicalOrder_AndFilterByNameAndType()
    {
        const string zone = "rec-paging.test";
        await CreatePrimaryAsync(_web, zone);
        foreach (string name in new[] { "g", "c", "a", "e", "b", "f", "d" })
            await AddAsync(zone, name, "A", "{\"address\":\"192.0.2." + (name[0] - 'a' + 1) + "\"}");

        List<JsonElement> all = await ItemsAsync(zone, "?limit=1000");
        Assert.Equal(
            ["@", "@", "a", "b", "c", "d", "e", "f", "g"],
            all.Select(static item => item.GetProperty("name").GetString())
        );
        Assert.Equal(["NS", "SOA"], all.Take(2).Select(static item => item.GetProperty("type").GetString()));

        List<string> paged = [];
        string? cursor = null;
        int pages = 0;
        do
        {
            string query = "/records?limit=4" + (cursor is null ? "" : "&cursor=" + Uri.EscapeDataString(cursor));
            JsonElement page = (await Send(HttpMethod.Get, zone + query)).Expect(HttpStatusCode.OK).Json;
            paged.AddRange(page.GetProperty("items").EnumerateArray().Select(IdOf));
            cursor = page.GetProperty("nextCursor").GetString();
            pages++;
        }
        while (cursor is not null);

        Assert.Equal(3, pages);
        Assert.Equal(all.Select(IdOf), paged);

        JsonElement exact = (await Send(HttpMethod.Get, zone + "/records?limit=9")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(JsonValueKind.Null, exact.GetProperty("nextCursor").ValueKind);
        JsonElement oneShort = (await Send(HttpMethod.Get, zone + "/records?limit=8")).Expect(HttpStatusCode.OK).Json;
        string last = oneShort.GetProperty("nextCursor").GetString() ?? "";

        // A cursor still works after the record it names is deleted.
        (await Send(HttpMethod.Delete, zone + "/records/" + IdOf(all[^2]))).Expect(HttpStatusCode.NoContent);
        JsonElement after = (await Send(HttpMethod.Get, zone + "/records?cursor=" + Uri.EscapeDataString(last)))
            .Expect(HttpStatusCode.OK).Json;
        Assert.Equal([IdOf(all[^1])], after.GetProperty("items").EnumerateArray().Select(IdOf));

        Assert.Equal(6, (await ItemsAsync(zone, "?type=A")).Count);
        Assert.Equal(7, (await ItemsAsync(zone, "?type=A&type=NS")).Count);
        Assert.Equal("c", Assert.Single(await ItemsAsync(zone, "?name=c")).GetProperty("name").GetString());
        Assert.Equal(2, (await ItemsAsync(zone, "?name=@")).Count);
        Assert.Single(await ItemsAsync(zone, "?name=c.rec-paging.test."));

        foreach (string query in new[] { "?limit=0", "?limit=1001", "?cursor=garbage", "?type=BOGUS", "?dnssec=yes",
            "?name=outside.test.", "?name=bad%20name" })
        {
            (await Send(HttpMethod.Get, zone + "/records" + query)).Expect(HttpStatusCode.BadRequest, "bad-request");
        }
    }

    [Fact]
    public async Task ZoneGrants_DecideWhoReadsAddsAndDeletesRecords()
    {
        const string zone = "rec-grants.test";
        await CreatePrimaryAsync(_web, zone);
        string id = IdOf(await AddAsync(zone, "host", "A", """{"address":"192.0.2.1"}"""));
        object body = Body("other", "A", """{"address":"192.0.2.2"}""");
        const string records = "zones/" + zone + "/records";

        string viewer = await UserSessionAsync(_web, "rec-viewer", PermissionFlag.ViewModifyDelete);
        GrantZone(_web, zone, "rec-viewer", PermissionFlag.View);
        (await _web.V1Async(HttpMethod.Get, records, session: viewer)).Expect(HttpStatusCode.OK);
        AssertForbidden(await _web.V1Async(HttpMethod.Post, records, body, viewer), "modify", zone);

        string editor = await UserSessionAsync(_web, "rec-editor", PermissionFlag.ViewModifyDelete);
        GrantZone(_web, zone, "rec-editor", PermissionFlag.ViewModify);
        (await _web.V1Async(HttpMethod.Post, records, body, editor)).Expect(HttpStatusCode.Created);
        AssertForbidden(await _web.V1Async(HttpMethod.Delete, records + "/" + id, session: editor), "delete", zone);

        string sectionViewer = await UserSessionAsync(_web, "rec-section-viewer", PermissionFlag.View);
        GrantZone(_web, zone, "rec-section-viewer", PermissionFlag.ViewModifyDelete);
        AssertForbidden(await _web.V1Async(HttpMethod.Post, records, body, sectionViewer), "modify", null);

        AssertForbidden(await _web.V1Async(HttpMethod.Get, "zones/no-such.test/records", session: editor),
            "view", "no-such.test");
        AssertForbidden(await AsAdminAsync(_web, HttpMethod.Get, "zones/no-such.test/records"), "view", "no-such.test");
    }

    [Fact]
    public async Task ASecondaryZone_ListsItsRecords_ButTakesNoChanges()
    {
        const string zone = "rec-copy.test";
        await using LoopbackServer primary = await LoopbackServer.StartAsync();
        AuthZoneInfo source = primary.Server.AuthZoneManager.CreatePrimaryZone(zone, false)
            ?? throw new InvalidOperationException("Zone exists.");
        source.Notify = AuthZoneNotify.None;
        source.ZoneTransfer = AuthZoneTransfer.UseSpecifiedNetworkACL;
        source.ZoneTransferNetworkACL = [NetworkAccessControl.Parse("127.0.0.0/8")];
        string address = "127.0.0.1:" + primary.EndPoints[0].Port.ToString(CultureInfo.InvariantCulture);

        (await AsAdminAsync(_web, HttpMethod.Post, "zones", new
        {
            name = zone,
            type = "secondary",
            primaryServers = new[] { address },
        })).Expect(HttpStatusCode.Created);

        (await Send(HttpMethod.Get, zone + "/records")).Expect(HttpStatusCode.OK);
        (await Send(HttpMethod.Post, zone, Body("host", "A", """{"address":"192.0.2.1"}""")))
            .Expect(HttpStatusCode.Conflict, "conflict");
    }

    [Fact]
    public async Task AForwarderZone_TakesFwdRecords_WithTheProxyPasswordWriteOnly()
    {
        const string zone = "rec-fwd.test";
        (await AsAdminAsync(_web, HttpMethod.Post, "zones", new
        {
            name = zone,
            type = "forwarder",
            forwarder = new { address = "this-server" },
        })).Expect(HttpStatusCode.Created);

        const string data = """
            {
              "protocol": "tcp",
              "address": "127.0.0.1:5353",
              "priority": 2,
              "dnssecValidation": true,
              "proxy": { "type": "http", "address": "127.0.0.1", "port": 8080, "username": "u", "password": "s3cret" }
            }
            """;
        V1Reply added = await Send(HttpMethod.Post, zone, Body("sub", "FWD", data, ttl: null));
        JsonElement record = added.Expect(HttpStatusCode.Created).Json;
        AssertJson(
            """
            {
              "protocol": "tcp",
              "address": "127.0.0.1:5353",
              "priority": 2,
              "dnssecValidation": true,
              "proxy": { "type": "http", "address": "127.0.0.1", "port": 8080, "username": "u", "passwordSet": true }
            }
            """,
            record.GetProperty("data")
        );
        Assert.Equal(0u, record.GetProperty("ttl").GetUInt32());
        Assert.DoesNotContain("s3cret", added.Json.GetRawText(), StringComparison.Ordinal);

        // A change that sends no password keeps the stored one.
        const string kept = """
            {
              "protocol": "tcp",
              "address": "127.0.0.1:5353",
              "priority": 3,
              "dnssecValidation": true,
              "proxy": { "type": "http", "address": "127.0.0.1", "port": 8080, "username": "u" }
            }
            """;
        record = (await Send(HttpMethod.Put, zone + "/records/" + IdOf(record), Body("sub", "FWD", kept, ttl: null)))
            .Expect(HttpStatusCode.OK).Json;
        DnsForwarderRecordData fwd = (DnsForwarderRecordData)Single(zone, "sub", DnsResourceRecordType.FWD).RDATA;
        Assert.Equal("s3cret", fwd.ProxyPassword);
        Assert.Equal(3, fwd.Priority);

        // Moving the proxy drops the stored password, so it can't be sent to a server the caller chose without
        // knowing it. Each row changes one part of the proxy and sends no password.
        string[] moved =
        [
            """{ "type": "http", "address": "192.0.2.66", "port": 8080, "username": "u" }""",
            """{ "type": "http", "address": "127.0.0.1", "port": 8081, "username": "u" }""",
            """{ "type": "socks5", "address": "127.0.0.1", "port": 8080, "username": "u" }""",
            """{ "type": "http", "address": "127.0.0.1", "port": 8080, "username": "v" }""",
        ];

        foreach (string proxy in moved)
        {
            V1Reply restored = await Send(
                HttpMethod.Put,
                zone + "/records/" + IdOf(record),
                Body("sub", "FWD", data, ttl: null)
            );
            record = restored.Expect(HttpStatusCode.OK).Json;
            string change = "{\"protocol\":\"tcp\",\"address\":\"127.0.0.1:5353\",\"proxy\":" + proxy + "}";

            V1Reply reply = await Send(
                HttpMethod.Put,
                zone + "/records/" + IdOf(record),
                Body("sub", "FWD", change, ttl: null)
            );
            record = reply.Expect(HttpStatusCode.OK).Json;

            DnsForwarderRecordData movedFwd =
                (DnsForwarderRecordData)Single(zone, "sub", DnsResourceRecordType.FWD).RDATA;
            Assert.True(string.IsNullOrEmpty(movedFwd.ProxyPassword), "Password kept after moving the proxy: " + proxy);
        }

        Assert.Equal(["ttl"], RefusedFields(await Send(HttpMethod.Post, zone, Body("x", "FWD", data, ttl: 60))));
        Assert.Equal(["data.address"], RefusedFields(await Send(HttpMethod.Post, zone,
            Body("x", "FWD", """{"protocol":"udp","address":"not a server!"}""", ttl: null))));
        Assert.Equal(["data.proxy.address", "data.proxy.port"], RefusedFields(await Send(HttpMethod.Post, zone,
            Body("x", "FWD", """{"address":"127.0.0.1","proxy":{"type":"socks5"}}""", ttl: null))));
    }

    [Fact]
    public async Task AppRecords_NameAnInstalledAppAndItsRecordClass()
    {
        const string zone = "rec-app.test";
        await CreatePrimaryAsync(_web, zone);
        MultipartFormDataContent upload = new()
        {
            { new StringContent("AutoPtr"), "name" },
            { new ByteArrayContent(Zips.AutoPtrApp()), "file", "app.zip" },
        };
        (await AsAdminAsync(_web, HttpMethod.Post, "apps", upload)).Expect(HttpStatusCode.Created);

        const string data = """
            {"app":"AutoPtr","class":"AutoPtr.App","data":"{\"prefix\":\"\",\"suffix\":\".home\"}"}
            """;
        JsonElement added = await AddAsync(zone, "*", "APP", data);
        AssertJson(data, added.GetProperty("data"));

        (await Send(HttpMethod.Post, zone, Body("*", "APP", data))).Expect(HttpStatusCode.Conflict, "conflict");
        Assert.Equal(["data.app"], RefusedFields(await Send(HttpMethod.Post, zone,
            Body("x", "APP", """{"app":"Missing","class":"Other.App","data":""}"""))));

        // The server makes Auto PTR's answers itself, so a record of that class needs no app, named or installed.
        const string unnamed = """{"class":"AutoPtr.App","data":"{\"suffix\":\".home\"}"}""";
        JsonElement noApp = await AddAsync(zone, "ptr-a", "APP", unnamed);
        Assert.Equal("Auto PTR", noApp.GetProperty("data").GetProperty("app").GetString());
        await AddAsync(zone, "ptr-b", "APP", """{"app":"Missing","class":"AutoPtr.App","data":"{}"}""");
        Assert.Equal(["data.data"], RefusedFields(await Send(HttpMethod.Post, zone,
            Body("x", "APP", """{"app":"Missing","class":"AutoPtr.App","data":""}"""))));
        Assert.Equal(["data.class"], RefusedFields(await Send(HttpMethod.Post, zone,
            Body("x", "APP", """{"app":"AutoPtr","class":"AutoPtr.Nope","data":""}"""))));
        Assert.Equal(["data.data"], RefusedFields(await Send(HttpMethod.Post, zone,
            Body("x", "APP", """{"app":"AutoPtr","class":"AutoPtr.App","data":"{broken"}"""))));
        Assert.Equal(["data.app", "data.class"], RefusedFields(await Send(HttpMethod.Post, zone,
            Body("x", "APP", """{"data":""}"""))));

        // A zone editor picks the app and class from GET /apps, whose apps: view Everyone holds by default.
        string editor = await UserSessionAsync(_web, "rec-app-editor", PermissionFlag.ViewModifyDelete);
        GrantZone(_web, zone, "rec-app-editor", PermissionFlag.ViewModifyDelete);
        Assert.True(_web.AuthManager.IsPermitted(
            PermissionSection.Apps,
            UserNamed(_web, "rec-app-editor"),
            PermissionFlag.View
        ));
        JsonElement app = Assert.Single(
            (await _web.V1Async(HttpMethod.Get, "apps", session: editor)).Expect(HttpStatusCode.OK).Json
                .GetProperty("items").EnumerateArray(),
            static item => item.GetProperty("name").GetString() == "AutoPtr"
        );
        Assert.Equal("AutoPtr.App", app.GetProperty("recordClasses")[0].GetProperty("class").GetString());
    }

    [Fact]
    public async Task AutomaticHints_FollowTheTargetsAddresses()
    {
        const string zone = "rec-hints.test";
        await CreatePrimaryAsync(_web, zone);
        await AddAsync(zone, "web", "HTTPS", """{"priority":1,"target":".","params":{},"autoIpv4Hint":true}""");

        async Task<string?> HintAsync()
        {
            JsonElement https = Assert.Single(await ItemsAsync(zone, "?type=HTTPS"));
            return https.GetProperty("data").GetProperty("params").TryGetProperty("ipv4hint", out JsonElement hint)
                ? hint.GetString()
                : null;
        }

        Assert.Null(await HintAsync());

        string id = IdOf(await AddAsync(zone, "web", "A", """{"address":"192.0.2.7"}"""));
        Assert.Equal("192.0.2.7", await HintAsync());

        (await Send(HttpMethod.Put, zone + "/records/" + id, Body("web", "A", """{"address":"192.0.2.8"}""")))
            .Expect(HttpStatusCode.OK);
        Assert.Equal("192.0.2.8", await HintAsync());

        string newId = IdOf(Assert.Single(await ItemsAsync(zone, "?name=web&type=A")));
        (await Send(HttpMethod.Delete, zone + "/records/" + newId)).Expect(HttpStatusCode.NoContent);
        Assert.Null(await HintAsync());
    }

    [Fact]
    public async Task ARecordId_ThatIsntOne_IsNotFound()
    {
        const string zone = "rec-ids.test";
        await CreatePrimaryAsync(_web, zone);

        foreach (string id in new[] { "x", "AAAA", Convert.ToBase64String(new byte[40]) })
        {
            (await Send(HttpMethod.Delete, zone + "/records/" + Uri.EscapeDataString(id)))
                .Expect(HttpStatusCode.NotFound, "not-found");
            (await Send(HttpMethod.Put, zone + "/records/" + Uri.EscapeDataString(id),
                Body("x", "A", """{"address":"192.0.2.1"}"""))).Expect(HttpStatusCode.NotFound, "not-found");
        }
    }

    /// <summary>Calls a path under /zones as the admin; a bare zone name means its records.</summary>
    private Task<V1Reply> Send(HttpMethod method, string zoneOrPath, object? body = null) =>
        AsAdminAsync(_web, method, "zones/" + (zoneOrPath.Contains('/') ? zoneOrPath : zoneOrPath + "/records"), body);

    private static string IdOf(JsonElement record) => record.GetProperty("id").GetString() ?? "";

    private async Task<JsonElement> AddAsync(string zone, string name, string type, string data, long? ttl = 300) =>
        (await Send(HttpMethod.Post, zone, Body(name, type, data, ttl))).Expect(HttpStatusCode.Created).Json;

    private async Task<List<JsonElement>> ItemsAsync(string zone, string query) =>
        Items(await Send(HttpMethod.Get, zone + "/records" + query));

    private static List<JsonElement> Items(V1Reply reply) =>
        [.. reply.Expect(HttpStatusCode.OK).Json.GetProperty("items").EnumerateArray()];

    private uint Serial(string zone) => RecordEditTests.SerialOf(_web.DnsServer, zone);

    private DnsResourceRecord Single(string zone, string name, DnsResourceRecordType type) =>
        Assert.Single(Zones.GetRecords(zone, name == "@" ? zone : name + "." + zone, type));

    internal static JsonObject Body(string name, string type, string data, long? ttl = 300)
    {
        JsonObject body = new()
        {
            ["name"] = name,
            ["type"] = type,
            ["data"] = JsonNode.Parse(data),
        };

        if (ttl is long value)
            body["ttl"] = value;

        return body;
    }

    private static JsonObject Soa(
        uint serial,
        uint refresh = 900,
        uint retry = 300,
        uint expire = 604800,
        long ttl = 900,
        string responsible = "hostadmin@rec-soa.test",
        string name = "@",
        bool dateScheme = false
    ) =>
        Body(
            name,
            "SOA",
            JsonSerializer.Serialize(new
            {
                primaryNameServer = "ns.rec-soa.test",
                responsiblePerson = responsible,
                serial,
                refresh,
                retry,
                expire,
                minimum = 300,
                serialDateScheme = dateScheme,
            }),
            ttl
        );
}
