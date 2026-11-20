using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using DnsServerCore.Dns.ResourceRecords;
using DnsServerCore.Dns.ZoneManagers;
using DnsServerCore.Tests.Auth;
using TechnitiumLibrary.Net.Dns;
using TechnitiumLibrary.Net.Dns.ResourceRecords;
using Xunit;

namespace DnsServerCore.Tests.Zones;

/// <summary>
/// Importing an RFC 1035 zone file into a primary zone through the HTTP API, which parses the file before the
/// zone manager merges or overwrites. Every test uses its own zone.
/// </summary>
public sealed class ZoneImportTests : IClassFixture<RunningWebService>
{
    private const string ZoneFile = """
        host        300 IN A    192.0.2.9
        new         300 IN A    192.0.2.10 ; added by import
        off         300 IN A    192.0.2.11 ; {"disabled": true, "comments": "parked"}
        @           300 IN MX   10 mail
        """;

    private readonly WebServiceHarness _web;

    public ZoneImportTests(RunningWebService running)
    {
        _web = running.Harness;
    }

    private AuthZoneManager Zones => _web.DnsServer.AuthZoneManager;

    [Fact]
    public async Task ImportWithOverwrite_ReplacesTheImportedRRsetsAndKeepsTheRest()
    {
        const string zone = "import-overwrite.test";
        await CreateZoneAsync(zone);

        (await ImportAsync(zone, ZoneFile, ("overwrite", "true"))).EnsureOk();

        Assert.Equal(["192.0.2.9"], Addresses(zone, "host." + zone));
        Assert.Equal(["192.0.2.10"], Addresses(zone, "new." + zone));
        Assert.Single(Zones.GetRecords(zone, "kept." + zone, DnsResourceRecordType.TXT));
        Assert.Single(Zones.GetRecords(zone, zone, DnsResourceRecordType.MX));
        // The space after the semicolon is spacing, not part of the comment.
        Assert.Equal("added by import", Zones.GetRecords(zone, "new." + zone, DnsResourceRecordType.A)[0]
            .GetAuthGenericRecordInfo().Comments);

        GenericRecordInfo off = Zones.GetRecords(zone, "off." + zone, DnsResourceRecordType.A)[0]
            .GetAuthGenericRecordInfo();
        Assert.True(off.Disabled);
        Assert.Equal("parked", off.Comments);
    }

    /// <summary>
    /// What a comment after a record's semicolon sets: one space after the semicolon is dropped and the rest is
    /// kept, and a JSON object sets the disabled flag and comment.
    /// </summary>
    [Theory]
    [InlineData("plain", false, "plain")]
    [InlineData(" spaced", false, "spaced")]
    [InlineData("  indented", false, " indented")]
    [InlineData(" two words ", false, "two words ")]
    [InlineData(" ", false, null)]
    [InlineData(" line one\\nline two", false, "line one\nline two")]
    [InlineData(" {\"disabled\": true, \"comments\": \"parked\"}", true, "parked")]
    [InlineData("{\"disabled\": false}", false, null)]
    [InlineData(" {not json", false, "{not json")]
    public void ZoneFileComment_SetsTheRecordsCommentAndDisabledFlag(
        string comment,
        bool disabled,
        string? comments
    )
    {
        Assert.Equal((disabled, comments), ZoneFileRecords.ReadComment(comment));
    }

    /// <summary>An export writes "; " before each comment, and reading it back gives the same comments.</summary>
    [Fact]
    public async Task ExportedComments_ReadBackUnchanged()
    {
        const string zone = "import-roundtrip.test";
        await CreateZoneAsync(zone);
        SetInfo(zone, "host." + zone, "the printer", false);
        SetInfo(zone, "kept." + zone, "{ starts with a brace", false);
        DnsResourceRecord parked = new(
            "parked." + zone,
            DnsResourceRecordType.A,
            DnsClass.IN,
            300,
            new DnsARecordData(IPAddress.Parse("192.0.2.12"))
        );
        parked.GetAuthGenericRecordInfo().Disabled = true;
        Zones.SetRecord(zone, parked);

        StringWriter text = new();
        await ZoneFileRecords.WriteAsync(Zones, zone, text);

        Assert.Contains("; the printer", text.ToString(), StringComparison.Ordinal);
        List<DnsResourceRecord> read = await ZoneFileRecords.ReadAsync(Zones, zone, new StringReader(text.ToString()));

        GenericRecordInfo InfoOf(string name) =>
            read.Single(record => record.Name == name).GetAuthGenericRecordInfo();

        Assert.Equal("the printer", InfoOf("host." + zone).Comments);
        Assert.Equal("{ starts with a brace", InfoOf("kept." + zone).Comments);
        Assert.True(InfoOf("parked." + zone).Disabled);
        Assert.Null(InfoOf("parked." + zone).Comments);
    }

    private void SetInfo(string zone, string name, string comments, bool disabled)
    {
        DnsResourceRecord record = Zones.GetEntriesFor(zone, name).Values.First()[0];
        GenericRecordInfo info = record.GetAuthGenericRecordInfo();
        info.Comments = comments;
        info.Disabled = disabled;
    }

    [Fact]
    public async Task ImportWithoutOverwrite_AddsToTheExistingRRsets()
    {
        const string zone = "import-merge.test";
        await CreateZoneAsync(zone);

        (await ImportAsync(zone, ZoneFile, ("overwrite", "false"))).EnsureOk();

        Assert.Equal(["192.0.2.1", "192.0.2.9"], Addresses(zone, "host." + zone));
        Assert.Single(Zones.GetRecords(zone, "kept." + zone, DnsResourceRecordType.TXT));
    }

    [Fact]
    public async Task ImportWithOverwriteZone_DeletesEverythingElseButKeepsTheSoa()
    {
        const string zone = "import-zone.test";
        await CreateZoneAsync(zone);
        uint serial = RecordEditTests.SerialOf(_web.DnsServer, zone);

        (await ImportAsync(zone, ZoneFile, ("overwriteZone", "true"))).EnsureOk();

        Assert.Equal(["192.0.2.9"], Addresses(zone, "host." + zone));
        Assert.Empty(Zones.GetRecords(zone, "kept." + zone, DnsResourceRecordType.TXT));
        Assert.Single(Zones.GetRecords(zone, zone, DnsResourceRecordType.SOA));
        Assert.True(RecordEditTests.SerialOf(_web.DnsServer, zone) > serial);
    }

    /// <summary>
    /// The file's serial is lower than the zone's. A lower serial normally only moves the zone's serial up by
    /// one, and overwriteSoaSerial makes the zone take it anyway.
    /// </summary>
    [Theory]
    [InlineData("import-soa-kept.test", false)]
    [InlineData("import-soa-taken.test", true)]
    public async Task ImportedSoa_ReplacesTheSoa_AndALowerSerialIsTakenOnlyWhenAsked(
        string zone,
        bool overwriteSoaSerial
    )
    {
        await CreateZoneAsync(zone);
        uint before = RecordEditTests.SerialOf(_web.DnsServer, zone);
        Assert.True(before > 1);
        string file = "@ 3600 IN SOA ns1." + zone + ". admin." + zone + ". 1 7200 1800 1209600 600\n";

        (await ImportAsync(zone, file, ("overwriteSoaSerial", overwriteSoaSerial ? "true" : "false"))).EnsureOk();

        DnsSOARecordData soa = (DnsSOARecordData)Zones.GetRecords(zone, zone, DnsResourceRecordType.SOA)[0].RDATA;
        Assert.Equal("ns1." + zone, soa.PrimaryNameServer);
        Assert.Equal(7200u, soa.Refresh);
        Assert.Equal(overwriteSoaSerial ? 1u : before + 1, soa.Serial);
    }

    [Fact]
    public async Task ImportOfANameOutsideTheZone_FailsAndChangesNothing()
    {
        const string zone = "import-outside.test";
        await CreateZoneAsync(zone);

        ApiReply reply = await ImportAsync(zone, "elsewhere.example. 300 IN TXT \"no\"\nhost 300 IN A 192.0.2.9\n");

        reply.AssertError("Cannot import records: the domain name 'elsewhere.example' does not belong to the zone '"
            + zone + "'.");
        Assert.Equal(["192.0.2.1"], Addresses(zone, "host." + zone));
    }

    [Fact]
    public async Task ImportIntoAMissingZone_Fails()
    {
        ApiReply reply = await ImportAsync("import-absent.test", ZoneFile);

        reply.AssertError("No such zone was found: import-absent.test");
    }

    private async Task CreateZoneAsync(string zone)
    {
        string token = await _web.AdminTokenAsync();
        (await _web.CallAsync("/api/zones/create", token, ("zone", zone), ("type", "Primary"))).EnsureOk();
        (await _web.CallAsync(
            "/api/zones/records/add",
            token,
            ("zone", zone),
            ("domain", "host." + zone),
            ("type", "A"),
            ("ipAddress", "192.0.2.1")
        )).EnsureOk();
        (await _web.CallAsync(
            "/api/zones/records/add",
            token,
            ("zone", zone),
            ("domain", "kept." + zone),
            ("type", "TXT"),
            ("text", "stays")
        )).EnsureOk();
    }

    private async Task<ApiReply> ImportAsync(string zone, string file, params (string Name, string Value)[] options) =>
        await _web.CallAsync(
            "/api/zones/import",
            await _web.AdminTokenAsync(),
            [("zone", zone), ("records", file), .. options]
        );

    private string[] Addresses(string zone, string name) =>
        Zones.GetRecords(zone, name, DnsResourceRecordType.A)
            .Select(static record => ((DnsARecordData)record.RDATA).Address.ToString())
            .Order()
            .ToArray();
}
