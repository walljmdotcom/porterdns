using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using DnsServerCore.Auth;
using DnsServerCore.Dns.ResourceRecords;
using DnsServerCore.Dns.ZoneManagers;
using DnsServerCore.Tests.Auth;
using TechnitiumLibrary.Net.Dns;
using TechnitiumLibrary.Net.Dns.ResourceRecords;
using Xunit;
using static DnsServerCore.Tests.Api.ZoneCalls;

namespace DnsServerCore.Tests.Api;

/// <summary>
/// /api/v1/zones/{name}/file and /import: zone file text out, in by merge or overwrite, and in by replace.
/// </summary>
public sealed class ZoneFileTests : IClassFixture<RunningWebService>
{
    private const string Imported = """
        host        300 IN A    192.0.2.9
        new         300 IN A    192.0.2.10 ; added by import
        off         300 IN A    192.0.2.11 ; {"disabled": true, "comments": "parked"}
        """;

    private readonly WebServiceHarness _web;

    public ZoneFileTests(RunningWebService running)
    {
        _web = running.Harness;
    }

    private AuthZoneManager Zones => _web.DnsServer.AuthZoneManager;

    [Fact]
    public async Task Export_WritesTheZoneFile_AndReplacingWithItChangesNothing()
    {
        const string zone = "export.test";
        await SeedAsync(zone);

        V1Reply export = await AsAdminAsync(_web, HttpMethod.Get, "zones/" + zone + "/file");

        Assert.Equal(HttpStatusCode.OK, export.Status);
        Assert.Equal("text/dns; charset=utf-8", export.ContentType);
        Assert.Equal("attachment; filename=\"export.test.zone\"", export.Header("Content-Disposition"));
        string text = await TextAsync(zone);
        Assert.Contains("; the printer", text, StringComparison.Ordinal);
        Assert.Contains("""; {"disabled":true,"comments":"parked"}""", text, StringComparison.Ordinal);

        string before = Snapshot(zone);
        V1Reply replaced = await AsAdminAsync(_web, HttpMethod.Put, "zones/" + zone + "/file", ZoneFile(text));

        // The SOA, the NS, and the three records SeedAsync adds.
        Assert.Equal(5, replaced.Expect(HttpStatusCode.OK).Json.GetProperty("imported").GetInt32());
        Assert.Equal(before, Snapshot(zone));
    }

    [Theory]
    [InlineData(false, new[] { "192.0.2.1", "192.0.2.9" })]
    [InlineData(true, new[] { "192.0.2.9" })]
    public async Task Import_MergesOrOverwritesRecordSets_AndKeepsTheRest(bool overwrite, string[] hostAddresses)
    {
        string zone = "import-" + (overwrite ? "overwrite" : "merge") + ".test";
        await SeedAsync(zone);

        V1Reply reply = await AsAdminAsync(
            _web,
            HttpMethod.Post,
            "zones/" + zone + "/import" + (overwrite ? "?overwrite=true" : ""),
            ZoneFile(Imported, "text/plain")
        );

        Assert.Equal(3, reply.Expect(HttpStatusCode.OK).Json.GetProperty("imported").GetInt32());
        Assert.Equal(hostAddresses, Addresses(zone, "host." + zone));
        Assert.Equal(["192.0.2.10"], Addresses(zone, "new." + zone));
        Assert.Single(Zones.GetRecords(zone, "kept." + zone, DnsResourceRecordType.TXT));
        Assert.Equal("added by import", InfoOf(zone, "new." + zone).Comments);
        Assert.True(InfoOf(zone, "off." + zone).Disabled);
        Assert.Equal("parked", InfoOf(zone, "off." + zone).Comments);
    }

    [Fact]
    public async Task Import_TakesAMultipartUpload()
    {
        const string zone = "import-upload.test";
        await SeedAsync(zone);
        using MultipartFormDataContent form = new();
        using ByteArrayContent file = new(Encoding.UTF8.GetBytes(Imported));
        file.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        form.Add(file, "file", "import.zone");

        (await AsAdminAsync(_web, HttpMethod.Post, "zones/" + zone + "/import", form)).Expect(HttpStatusCode.OK);

        Assert.Equal(["192.0.2.10"], Addresses(zone, "new." + zone));

        using StringContent other = new("x");
        using MultipartFormDataContent empty = new() { { other, "other" } };
        Assert.Equal(
            ["file"],
            RefusedFields(await AsAdminAsync(_web, HttpMethod.Post, "zones/" + zone + "/import", empty))
        );
    }

    public static TheoryData<string, string> BadFiles => new()
    {
        { "host 300 IN A 192.0.2.1\nhost 300 IN A not-an-address\n", "Line 2 couldn't be read." },
        { "$INCLUDE other.zone\n", "Line 1 uses $INCLUDE, which isn't supported." },
        { "elsewhere.example. 300 IN TXT \"no\"\n", "'elsewhere.example' is outside the zone." },
        { "host 300 CH TXT \"no\"\n", "'host.import-bad.test' isn't class IN. Only IN records can be imported." },
        { "@ 300 IN CNAME elsewhere.example.\n", "The zone refused a record in the file, so nothing changed." },
    };

    [Theory]
    [MemberData(nameof(BadFiles))]
    public async Task AFileTheZoneCantTake_IsRefusedAndChangesNothing(string text, string message)
    {
        const string zone = "import-bad.test";
        if (Zones.GetAuthZoneInfo(zone) is null)
            await SeedAsync(zone);

        string before = Snapshot(zone);

        (HttpMethod Method, string Path)[] calls =
            [(HttpMethod.Post, "/import?overwrite=true"), (HttpMethod.Put, "/file")];

        foreach ((HttpMethod method, string path) in calls)
        {
            V1Reply reply = await AsAdminAsync(_web, method, "zones/" + zone + path, ZoneFile(text));

            Assert.Equal(["file"], RefusedFields(reply));
            Assert.Equal([message], Messages(reply, "file"));
            Assert.Equal(before, Snapshot(zone));
        }
    }

    [Fact]
    public async Task Replace_DropsRecordsTheFileLacksButKeepsTheSoa()
    {
        const string zone = "replace.test";
        await SeedAsync(zone);
        uint serial = Zones.GetAuthZoneInfo(zone)?.ApexZone.GetZoneSoaSerial() ?? 0;

        (await AsAdminAsync(_web, HttpMethod.Put, "zones/" + zone + "/file", ZoneFile("only 300 IN A 192.0.2.7\n")))
            .Expect(HttpStatusCode.OK);

        Assert.Equal(["192.0.2.7"], Addresses(zone, "only." + zone));
        Assert.Empty(Addresses(zone, "host." + zone));
        Assert.Empty(Zones.GetRecords(zone, "kept." + zone, DnsResourceRecordType.TXT));
        Assert.Single(Zones.GetRecords(zone, zone, DnsResourceRecordType.SOA));
        Assert.True((Zones.GetAuthZoneInfo(zone)?.ApexZone.GetZoneSoaSerial() ?? 0) > serial);
    }

    /// <summary>
    /// An imported SOA replaces the zone's, but the file's serial is lower than the zone's, so the zone's serial only
    /// moves up by one.
    /// </summary>
    [Fact]
    public async Task AnImportedSoa_ReplacesTheSoa_AndALowerSerialCountsUpFromTheZones()
    {
        const string zone = "import-soa.test";
        await SeedAsync(zone);
        uint before = Zones.GetAuthZoneInfo(zone)?.ApexZone.GetZoneSoaSerial() ?? 0;
        Assert.True(before > 1);
        string file = "@ 3600 IN SOA ns1." + zone + ". admin." + zone + ". 1 7200 1800 1209600 600\n";

        (await AsAdminAsync(_web, HttpMethod.Post, "zones/" + zone + "/import", ZoneFile(file)))
            .Expect(HttpStatusCode.OK);

        DnsSOARecordData soa = (DnsSOARecordData)Zones.GetRecords(zone, zone, DnsResourceRecordType.SOA)[0].RDATA;
        Assert.Equal("ns1." + zone, soa.PrimaryNameServer);
        Assert.Equal(7200u, soa.Refresh);
        Assert.Equal(before + 1, soa.Serial);
    }

    /// <summary>A zone that doesn't exist answers as one the caller has no grant on, even to the admin.</summary>
    [Fact]
    public async Task ImportIntoAMissingZone_IsRefused()
    {
        V1Reply reply = await AsAdminAsync(_web, HttpMethod.Post, "zones/import-absent.test/import", ZoneFile(Imported));

        AssertForbidden(reply, "modify", "import-absent.test");
        Assert.Null(Zones.GetAuthZoneInfo("import-absent.test"));
    }

    [Fact]
    public async Task BadRequests_GetTheirProblem()
    {
        const string zone = "import-requests.test";
        await SeedAsync(zone);

        (await AsAdminAsync(_web, HttpMethod.Post, "zones/" + zone + "/import?overwrite=maybe", ZoneFile("")))
            .Expect(HttpStatusCode.BadRequest, "bad-request");
        (await AsAdminAsync(_web, HttpMethod.Post, "zones/" + zone + "/import", new { records = "x" }))
            .Expect(HttpStatusCode.UnsupportedMediaType, "unsupported-media-type");

        ByteArrayContent latin1 = new([0x68, 0x6f, 0x73, 0x74, 0xe9]);
        latin1.Headers.ContentType = new MediaTypeHeaderValue("text/dns");
        (await AsAdminAsync(_web, HttpMethod.Put, "zones/" + zone + "/file", latin1))
            .Expect(HttpStatusCode.BadRequest, "bad-request");
        (await AsAdminAsync(_web, HttpMethod.Put, "zones/" + zone + "/file", new { text = "x" }))
            .Expect(HttpStatusCode.UnsupportedMediaType, "unsupported-media-type");
        (await AsAdminAsync(_web, HttpMethod.Get, "zones/" + zone + "/file?x=1")).Expect(HttpStatusCode.OK);
    }

    [Fact]
    public async Task AZoneViewer_CanExportButNotImport()
    {
        const string zone = "export-viewer.test";
        await SeedAsync(zone);
        string session = await UserSessionAsync(_web, "zone-file-viewer", PermissionFlag.ViewModify);
        GrantZone(_web, zone, "zone-file-viewer", PermissionFlag.View);

        (await _web.V1Async(HttpMethod.Get, "zones/" + zone + "/file", session: session)).Expect(HttpStatusCode.OK);
        AssertForbidden(
            await _web.V1Async(HttpMethod.Post, "zones/" + zone + "/import", ZoneFile(Imported), session),
            "modify",
            zone
        );
    }

    /// <summary>A primary zone with a commented A record at host, a TXT at kept, and a disabled A at off.</summary>
    private async Task SeedAsync(string zone)
    {
        await CreatePrimaryAsync(_web, zone);
        DnsResourceRecord host = Address("host." + zone, "192.0.2.1");
        host.GetAuthGenericRecordInfo().Comments = "the printer";
        Zones.SetRecord(zone, host);
        Zones.SetRecord(zone, new DnsResourceRecord(
            "kept." + zone,
            DnsResourceRecordType.TXT,
            DnsClass.IN,
            300,
            new DnsTXTRecordData("stays")
        ));
        DnsResourceRecord off = Address("off." + zone, "192.0.2.11");
        off.GetAuthGenericRecordInfo().Disabled = true;
        off.GetAuthGenericRecordInfo().Comments = "parked";
        Zones.SetRecord(zone, off);
    }

    private async Task<string> TextAsync(string zone)
    {
        using HttpRequestMessage request = new(HttpMethod.Get, "api/v1/zones/" + zone + "/file");
        request.Headers.Add("Cookie", WebServiceHarness.WebCookie + "=" + await _web.AdminSessionAsync());
        using HttpClient http = new() { BaseAddress = _web.BaseAddress };
        using HttpResponseMessage response = await http.SendAsync(request, TestContext.Current.CancellationToken);
        return await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
    }

    /// <summary>Every record but the SOA, with its comment and disabled flag, in a stable order.</summary>
    private string Snapshot(string zone)
    {
        List<DnsResourceRecord> records = [];
        Zones.ListAllZoneRecords(zone, records);

        return string.Join('\n', records
            .Where(static record => record.Type != DnsResourceRecordType.SOA)
            .Select(static record =>
            {
                GenericRecordInfo info = record.GetAuthGenericRecordInfo();
                return record.Name + " " + record.Type + " " + record.TTL + " " + record.RDATA + " " + info.Disabled
                    + " " + info.Comments;
            })
            .Order(StringComparer.Ordinal));
    }

    private GenericRecordInfo InfoOf(string zone, string name) =>
        Zones.GetRecords(zone, name, DnsResourceRecordType.A)[0].GetAuthGenericRecordInfo();

    private string[] Addresses(string zone, string name) =>
        [.. Zones.GetRecords(zone, name, DnsResourceRecordType.A)
            .Select(static record => ((DnsARecordData)record.RDATA).Address.ToString())
            .Order(StringComparer.Ordinal)];

    private static DnsResourceRecord Address(string name, string address) =>
        new(name, DnsResourceRecordType.A, DnsClass.IN, 300, new DnsARecordData(IPAddress.Parse(address)));
}
