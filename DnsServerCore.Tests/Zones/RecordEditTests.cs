using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using DnsServerCore.Dns;
using DnsServerCore.Dns.ResourceRecords;
using DnsServerCore.Dns.ZoneManagers;
using DnsServerCore.Tests.Blocking;
using DnsServerCore.Tests.Config;
using TechnitiumLibrary.Net.Dns;
using TechnitiumLibrary.Net.Dns.ResourceRecords;
using Xunit;

namespace DnsServerCore.Tests.Zones;

/// <summary>
/// Record changes made through the zone manager of a server that isn't listening, and what each
/// change does to the zone's SOA serial.
/// </summary>
public sealed class RecordEditTests
{
    private const string Zone = "records.test";
    private const string Name = "item." + Zone;

    [Theory]
    [InlineData(DnsResourceRecordType.A)]
    [InlineData(DnsResourceRecordType.AAAA)]
    [InlineData(DnsResourceRecordType.CNAME)]
    [InlineData(DnsResourceRecordType.MX)]
    [InlineData(DnsResourceRecordType.TXT)]
    [InlineData(DnsResourceRecordType.SRV)]
    [InlineData(DnsResourceRecordType.PTR)]
    [InlineData(DnsResourceRecordType.CAA)]
    [InlineData(DnsResourceRecordType.NS)]
    public async Task AddUpdateDelete_ChangesWhatTheZoneAnswersAndBumpsTheSerialEachTime(DnsResourceRecordType type)
    {
        using ConfigFolder folder = new();
        await using LogManager log = new(false, folder.Path);
        await using DnsServer server = ServerConfigCompatibilityTests.NewServer(folder, log);
        AuthZoneManager zones = server.AuthZoneManager;
        Assert.NotNull(zones.CreatePrimaryZone(Zone, false));
        uint start = SerialOf(server);

        (DnsResourceRecordData first, DnsResourceRecordData second) = DataFor(type);
        DnsResourceRecord added = new(Name, type, DnsClass.IN, 300, first);
        DnsResourceRecord updated = new(Name, type, DnsClass.IN, 300, second);

        // A name holds one CNAME, so AddRecord refuses the type and SetRecord adds it.
        if (type == DnsResourceRecordType.CNAME)
            zones.SetRecord(Zone, added);
        else
            Assert.True(zones.AddRecord(Zone, added));

        Assert.Equal([first], Answered(server, type));
        Assert.Equal(start + 1, SerialOf(server));

        zones.UpdateRecord(Zone, added, updated);
        Assert.Equal([second], Answered(server, type));
        Assert.Equal(start + 2, SerialOf(server));

        Assert.True(zones.DeleteRecord(Zone, Name, type, second));
        Assert.Empty(Answered(server, type));
        Assert.Empty(zones.GetRecords(Zone, Name, type));
        Assert.Equal(start + 3, SerialOf(server));
    }

    [Fact]
    public async Task SetRecord_ReplacesEveryRecordOfThatTypeAtTheName()
    {
        using ConfigFolder folder = new();
        await using LogManager log = new(false, folder.Path);
        await using DnsServer server = ServerConfigCompatibilityTests.NewServer(folder, log);
        AuthZoneManager zones = server.AuthZoneManager;
        zones.CreatePrimaryZone(Zone, false);

        zones.AddRecord(Zone, ARecord("192.0.2.1"));
        zones.AddRecord(Zone, ARecord("192.0.2.2"));
        zones.AddRecord(Zone, new DnsResourceRecord(Name, DnsResourceRecordType.TXT, DnsClass.IN, 300, new DnsTXTRecordData("kept")));
        Assert.Equal(2, zones.GetRecords(Zone, Name, DnsResourceRecordType.A).Count);

        zones.SetRecord(Zone, ARecord("192.0.2.3"));

        Assert.Equal([new DnsARecordData(IPAddress.Parse("192.0.2.3"))], Answered(server, DnsResourceRecordType.A));
        Assert.Single(zones.GetRecords(Zone, Name, DnsResourceRecordType.TXT));
    }

    [Fact]
    public async Task ChangesThatDoNothing_LeaveTheSerialAlone()
    {
        using ConfigFolder folder = new();
        await using LogManager log = new(false, folder.Path);
        await using DnsServer server = ServerConfigCompatibilityTests.NewServer(folder, log);
        AuthZoneManager zones = server.AuthZoneManager;
        zones.CreatePrimaryZone(Zone, false);
        zones.AddRecord(Zone, ARecord("192.0.2.1"));
        uint serial = SerialOf(server);

        Assert.False(zones.AddRecord(Zone, ARecord("192.0.2.1")));
        Assert.False(zones.DeleteRecord(Zone, Name, DnsResourceRecordType.A, new DnsARecordData(IPAddress.Parse("192.0.2.9"))));
        Assert.False(zones.DeleteRecords(Zone, "missing." + Zone, DnsResourceRecordType.A));

        Assert.Equal(serial, SerialOf(server));
    }

    [Fact]
    public async Task SerialWithoutDateScheme_StartsAtOneAndCountsEveryKindOfChange()
    {
        using ConfigFolder folder = new();
        await using LogManager log = new(false, folder.Path);
        await using DnsServer server = ServerConfigCompatibilityTests.NewServer(folder, log);
        AuthZoneManager zones = server.AuthZoneManager;
        zones.CreatePrimaryZone(Zone, false);
        Assert.Equal(1u, SerialOf(server));

        zones.SetRecord(Zone, ARecord("192.0.2.1"));
        zones.AddRecord(Zone, ARecord("192.0.2.2"));
        zones.UpdateRecord(Zone, ARecord("192.0.2.2"), ARecord("192.0.2.3"));
        zones.DeleteRecord(Zone, Name, DnsResourceRecordType.A, new DnsARecordData(IPAddress.Parse("192.0.2.3")));
        zones.DeleteRecords(Zone, Name, DnsResourceRecordType.A);

        Assert.Equal(6u, SerialOf(server));
    }

    [Fact]
    public async Task SoaSetWithHigherSerial_TakesThatSerial_AndALowerOneOnlyIncrements()
    {
        using ConfigFolder folder = new();
        await using LogManager log = new(false, folder.Path);
        await using DnsServer server = ServerConfigCompatibilityTests.NewServer(folder, log);
        AuthZoneManager zones = server.AuthZoneManager;
        zones.CreatePrimaryZone(Zone, false);

        zones.SetRecord(Zone, SoaWithSerial(server, 5000));
        Assert.Equal(5000u, SerialOf(server));

        zones.SetRecord(Zone, SoaWithSerial(server, 10));
        Assert.Equal(5001u, SerialOf(server));
    }

    /// <summary>
    /// The date scheme reads the UTC clock, so each check accepts the date from before or after the
    /// call and only checks the counter when the date didn't change during the test.
    /// </summary>
    [Fact]
    public async Task SerialWithDateScheme_IsTodayFollowedByACounterThatCountsChanges()
    {
        using ConfigFolder folder = new();
        await using LogManager log = new(false, folder.Path);
        await using DnsServer server = ServerConfigCompatibilityTests.NewServer(folder, log);
        AuthZoneManager zones = server.AuthZoneManager;

        uint before = Today();
        zones.CreatePrimaryZone(Zone, true);
        zones.AddRecord(Zone, ARecord("192.0.2.1"));
        uint afterAdd = SerialOf(server);
        zones.DeleteRecords(Zone, Name, DnsResourceRecordType.A);
        uint afterDelete = SerialOf(server);
        uint after = Today();

        Assert.Contains(afterAdd / 100, new[] { before, after });
        Assert.Contains(afterDelete / 100, new[] { before, after });
        Assert.True(afterDelete > afterAdd);
        if (before == after)
        {
            Assert.Equal(before * 100 + 1, afterAdd);
            Assert.Equal(before * 100 + 2, afterDelete);
        }
    }

    /// <summary>
    /// The counter has two digits. Past 99 changes in a day the serial runs on into the next date's
    /// range and keeps counting from there, so it never goes backwards.
    /// </summary>
    [Fact]
    public async Task SerialWithDateScheme_KeepsIncreasingPastNinetyNineChangesInADay()
    {
        using ConfigFolder folder = new();
        await using LogManager log = new(false, folder.Path);
        await using DnsServer server = ServerConfigCompatibilityTests.NewServer(folder, log);
        AuthZoneManager zones = server.AuthZoneManager;
        zones.CreatePrimaryZone(Zone, true);

        uint previous = SerialOf(server);
        for (int i = 0; i < 120; i++)
        {
            zones.SetRecord(Zone, ARecord("192.0.2." + (i % 2 + 1).ToString(CultureInfo.InvariantCulture)));
            uint serial = SerialOf(server);
            Assert.True(serial > previous, $"Change {i} moved the serial from {previous} to {serial}.");
            previous = serial;
        }
    }

    [Fact]
    public async Task DisabledRecord_IsNotAnsweredOrTransferred()
    {
        using ConfigFolder folder = new();
        await using LogManager log = new(false, folder.Path);
        await using DnsServer server = ServerConfigCompatibilityTests.NewServer(folder, log);
        AuthZoneManager zones = server.AuthZoneManager;
        zones.CreatePrimaryZone(Zone, false);

        DnsResourceRecord disabled = ARecord("192.0.2.1");
        disabled.GetAuthGenericRecordInfo().Disabled = true;
        zones.SetRecord(Zone, disabled);

        Assert.Single(zones.GetRecords(Zone, Name, DnsResourceRecordType.A));
        Assert.Empty(Answered(server, DnsResourceRecordType.A));
        Assert.DoesNotContain(zones.QueryZoneTransferRecords(Zone), static record => record.Type == DnsResourceRecordType.A);
    }

    [Fact]
    public async Task DisabledFlagCommentsAndExpiry_SurviveSavingAndLoadingTheZone()
    {
        using ConfigFolder folder = new();
        await using LogManager log = new(false, folder.Path);
        using MemoryStream saved = new();

        await using (DnsServer server = ServerConfigCompatibilityTests.NewServer(folder, log))
        {
            server.AuthZoneManager.CreatePrimaryZone(Zone, false);

            DnsResourceRecord record = ARecord("192.0.2.1");
            GenericRecordInfo info = record.GetAuthGenericRecordInfo();
            info.Disabled = true;
            info.Comments = "printer on the landing";
            info.ExpiryTtl = 86400;
            info.LastModified = DateTime.UtcNow;
            server.AuthZoneManager.SetRecord(Zone, record);

            server.AuthZoneManager.WriteZoneTo(Zone, saved);
        }

        using ConfigFolder otherFolder = new();
        await using LogManager otherLog = new(false, otherFolder.Path);
        await using DnsServer other = ServerConfigCompatibilityTests.NewServer(otherFolder, otherLog);
        saved.Position = 0;
        other.AuthZoneManager.LoadZoneFrom(saved, DateTime.UtcNow);

        DnsResourceRecord loaded = Assert.Single(other.AuthZoneManager.GetRecords(Zone, Name, DnsResourceRecordType.A));
        GenericRecordInfo loadedInfo = loaded.GetAuthGenericRecordInfo();
        Assert.True(loadedInfo.Disabled);
        Assert.Equal("printer on the landing", loadedInfo.Comments);
        Assert.Equal(86400u, loadedInfo.ExpiryTtl);
    }

    /// <summary>
    /// The zone file holds a comment as UTF-8 behind a one-byte length, so the limit is 255 bytes. A limit in
    /// characters let a comment of multibyte characters in, and then every save of its zone failed.
    /// </summary>
    [Theory]
    [InlineData(255, "a", true)]
    [InlineData(256, "a", false)]
    [InlineData(127, "é", true)]
    [InlineData(128, "é", false)]
    [InlineData(200, "é", false)]
    [InlineData(63, "😀", true)]
    [InlineData(64, "😀", false)]
    [InlineData(1, "a", true)]
    public async Task Comments_AreLimitedTo255Utf8Bytes_SoEveryAcceptedOneSaves(int repeat, string unit, bool accepted)
    {
        using ConfigFolder folder = new();
        await using LogManager log = new(false, folder.Path);
        await using DnsServer server = ServerConfigCompatibilityTests.NewServer(folder, log);
        server.AuthZoneManager.CreatePrimaryZone(Zone, false);
        string comment = string.Concat(Enumerable.Repeat(unit, repeat));

        DnsResourceRecord record = ARecord("192.0.2.1");
        GenericRecordInfo info = record.GetAuthGenericRecordInfo();
        if (!accepted)
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => info.Comments = comment);
            return;
        }

        info.Comments = comment;
        server.AuthZoneManager.SetRecord(Zone, record);
        using MemoryStream saved = new();
        server.AuthZoneManager.WriteZoneTo(Zone, saved);

        using ConfigFolder otherFolder = new();
        await using LogManager otherLog = new(false, otherFolder.Path);
        await using DnsServer other = ServerConfigCompatibilityTests.NewServer(otherFolder, otherLog);
        saved.Position = 0;
        other.AuthZoneManager.LoadZoneFrom(saved, DateTime.UtcNow);

        DnsResourceRecord loaded = Assert.Single(other.AuthZoneManager.GetRecords(Zone, Name, DnsResourceRecordType.A));
        Assert.Equal(comment, loaded.GetAuthGenericRecordInfo().Comments);
    }

    [Fact]
    public async Task RecordWithExpiryTtl_IsDeletedOnceItExpires_AndOthersStay()
    {
        using ConfigFolder folder = new();
        await using LogManager log = new(false, folder.Path);
        await using DnsServer server = ServerConfigCompatibilityTests.NewServer(folder, log);
        AuthZoneManager zones = server.AuthZoneManager;
        zones.CreatePrimaryZone(Zone, false);

        DnsResourceRecord kept = new("kept." + Zone, DnsResourceRecordType.A, DnsClass.IN, 300, new DnsARecordData(IPAddress.Parse("192.0.2.2")));
        zones.SetRecord(Zone, kept);

        DnsResourceRecord expiring = ARecord("192.0.2.1");
        GenericRecordInfo info = expiring.GetAuthGenericRecordInfo();
        info.ExpiryTtl = 1;
        info.LastModified = DateTime.UtcNow;
        zones.SetRecord(Zone, expiring);
        uint serial = SerialOf(server);

        // The expiry timer removes the record first and bumps the serial after, so wait for both.
        await DnsRequest.WaitUntilAsync(
            () => zones.GetRecords(Zone, Name, DnsResourceRecordType.A).Count == 0 && SerialOf(server) != serial,
            "the expiring record to be deleted and the serial to change"
        );

        Assert.Single(zones.GetRecords(Zone, "kept." + Zone, DnsResourceRecordType.A));
        Assert.Equal(serial + 1, SerialOf(server));
    }

    internal static uint SerialOf(DnsServer server, string zone = Zone) =>
        ((DnsSOARecordData)server.AuthZoneManager.GetRecords(zone, zone, DnsResourceRecordType.SOA)[0].RDATA).Serial;

    private static DnsResourceRecord ARecord(string address) =>
        new(Name, DnsResourceRecordType.A, DnsClass.IN, 300, new DnsARecordData(IPAddress.Parse(address)));

    private static DnsResourceRecord SoaWithSerial(DnsServer server, uint serial)
    {
        DnsResourceRecord current = server.AuthZoneManager.GetRecords(Zone, Zone, DnsResourceRecordType.SOA)[0];
        DnsSOARecordData soa = (DnsSOARecordData)current.RDATA;

        return new DnsResourceRecord(
            Zone,
            DnsResourceRecordType.SOA,
            DnsClass.IN,
            current.TTL,
            new DnsSOARecordData(soa.PrimaryNameServer, soa.ResponsiblePerson, serial, soa.Refresh, soa.Retry, soa.Expire, soa.Minimum)
        );
    }

    private static uint Today() => uint.Parse(DateTime.UtcNow.ToString("yyyyMMdd", CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);

    /// <summary>The record data of that type the zone gives for <see cref="Name"/>, answer or referral.</summary>
    private static List<DnsResourceRecordData> Answered(DnsServer server, DnsResourceRecordType type)
    {
        DnsDatagram? response = server.AuthZoneManager.Query(DnsRequest.For(Name, type), false);
        Assert.NotNull(response);

        return response.Answer
            .Concat(response.Authority)
            .Where(record => record.Type == type && record.Name.Equals(Name, StringComparison.OrdinalIgnoreCase))
            .Select(static record => record.RDATA)
            .ToList();
    }

    private static (DnsResourceRecordData First, DnsResourceRecordData Second) DataFor(DnsResourceRecordType type) => type switch
    {
        DnsResourceRecordType.A => (new DnsARecordData(IPAddress.Parse("192.0.2.1")), new DnsARecordData(IPAddress.Parse("192.0.2.2"))),
        DnsResourceRecordType.AAAA => (new DnsAAAARecordData(IPAddress.Parse("2001:db8::1")), new DnsAAAARecordData(IPAddress.Parse("2001:db8::2"))),
        DnsResourceRecordType.CNAME => (new DnsCNAMERecordData("one.example"), new DnsCNAMERecordData("two.example")),
        DnsResourceRecordType.MX => (new DnsMXRecordData(10, "mx1.example"), new DnsMXRecordData(20, "mx2.example")),
        DnsResourceRecordType.TXT => (new DnsTXTRecordData("first"), new DnsTXTRecordData("second")),
        DnsResourceRecordType.SRV => (new DnsSRVRecordData(1, 5, 5060, "sip1.example"), new DnsSRVRecordData(2, 5, 5061, "sip2.example")),
        DnsResourceRecordType.PTR => (new DnsPTRRecordData("one.example"), new DnsPTRRecordData("two.example")),
        DnsResourceRecordType.CAA => (new DnsCAARecordData(0, "issue", "ca-one.example"), new DnsCAARecordData(0, "issue", "ca-two.example")),
        DnsResourceRecordType.NS => (new DnsNSRecordData("ns1.example"), new DnsNSRecordData("ns2.example")),
        _ => throw new ArgumentOutOfRangeException(nameof(type)),
    };
}
