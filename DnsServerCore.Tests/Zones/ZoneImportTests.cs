using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using DnsServerCore.Dns.ResourceRecords;
using DnsServerCore.Dns.ZoneManagers;
using DnsServerCore.Tests.Api;
using DnsServerCore.Tests.Auth;
using TechnitiumLibrary.Net.Dns;
using TechnitiumLibrary.Net.Dns.ResourceRecords;
using Xunit;

namespace DnsServerCore.Tests.Zones;

/// <summary>
/// Reading and writing RFC 1035 zone file text with <see cref="ZoneFileRecords"/>: what a comment after a record sets,
/// and that an export reads back the same. Every test uses its own zone.
/// </summary>
public sealed class ZoneImportTests : IClassFixture<RunningWebService>
{
    private readonly WebServiceHarness _web;

    public ZoneImportTests(RunningWebService running)
    {
        _web = running.Harness;
    }

    private AuthZoneManager Zones => _web.DnsServer.AuthZoneManager;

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
        await ZoneCalls.CreatePrimaryAsync(_web, zone);
        Zones.SetRecord(zone, Address("host." + zone, "192.0.2.1"));
        Zones.SetRecord(
            zone,
            new DnsResourceRecord("kept." + zone, DnsResourceRecordType.TXT, DnsClass.IN, 300, new DnsTXTRecordData("x"))
        );
        SetInfo(zone, "host." + zone, "the printer", false);
        SetInfo(zone, "kept." + zone, "{ starts with a brace", false);
        DnsResourceRecord parked = Address("parked." + zone, "192.0.2.12");
        parked.GetAuthGenericRecordInfo().Disabled = true;
        Zones.SetRecord(zone, parked);

        using StringWriter text = new();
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

    private static DnsResourceRecord Address(string name, string address) =>
        new(name, DnsResourceRecordType.A, DnsClass.IN, 300, new DnsARecordData(IPAddress.Parse(address)));
}
