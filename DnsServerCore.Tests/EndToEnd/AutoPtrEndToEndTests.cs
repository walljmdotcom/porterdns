using System;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using DnsServerCore.Dns;
using DnsServerCore.Dns.ResourceRecords;
using DnsServerCore.Tests.Blocking;
using TechnitiumLibrary.Net.Dns;
using TechnitiumLibrary.Net.Dns.ResourceRecords;
using Xunit;

namespace DnsServerCore.Tests.EndToEnd;

/// <summary>
/// Made-up PTR answers, as upstream's Auto PTR app gave them, from the server itself: an APP record
/// at a reverse zone's top naming the app's class answers every address under it.
/// </summary>
public sealed class AutoPtrEndToEndTests
{
    private const string Zone4 = "1.168.192.in-addr.arpa";
    private const string Zone6 = "0.0.0.0.0.0.0.0.8.b.d.0.1.0.0.2.ip6.arpa";

    [Fact]
    public async Task AnAddressUnderTheRecord_AnswersWithANameMadeFromIt()
    {
        await using LoopbackServer server = await LoopbackServer.StartAsync();
        AddAutoPtr(server, Zone4, """{ "prefix": "host-", "suffix": ".home.test", "ipSeparator": "-" }""");
        AddAutoPtr(server, Zone6, """{ "suffix": ".v6.home.test" }""");

        DnsDatagram v4 = await server.QueryAsync("57." + Zone4, DnsResourceRecordType.PTR);
        Assert.Equal(DnsResponseCode.NoError, v4.RCODE);
        Assert.True(v4.AuthoritativeAnswer);
        DnsResourceRecord ptr = Assert.Single(v4.Answer);
        Assert.Equal("host-192-168-1-57.home.test", Assert.IsType<DnsPTRRecordData>(ptr.RDATA).Domain);
        Assert.Equal(900u, ptr.TTL);

        // No separator joins an IPv6 address's eight groups into one label.
        string v6Name = "1.0.0.0.0.0.0.0.0.0.0.0.0.0.0.0." + Zone6;
        DnsDatagram v6 = await server.QueryAsync(v6Name, DnsResourceRecordType.PTR);
        Assert.Equal(
            "20010db8000000000000000000000001.v6.home.test",
            Assert.IsType<DnsPTRRecordData>(Assert.Single(v6.Answer).RDATA).Domain
        );
    }

    [Fact]
    public async Task AnotherType_HasNoData_AndANameThatIsNoAddress_DoesNotExist()
    {
        await using LoopbackServer server = await LoopbackServer.StartAsync();
        AddAutoPtr(server, Zone4, """{ "suffix": ".home.test", "ipSeparator": "." }""");

        DnsDatagram txt = await server.QueryAsync("57." + Zone4, DnsResourceRecordType.TXT);
        Assert.Equal(DnsResponseCode.NoError, txt.RCODE);
        Assert.Empty(txt.Answer);
        Assert.Equal(DnsResourceRecordType.SOA, Assert.Single(txt.Authority).Type);

        DnsDatagram notAnAddress = await server.QueryAsync("x.y." + Zone4, DnsResourceRecordType.PTR);
        Assert.Equal(DnsResponseCode.NxDomain, notAnAddress.RCODE);
        Assert.Empty(notAnAddress.Answer);

        // The record's own name has nothing but the record.
        DnsDatagram top = await server.QueryAsync(Zone4, DnsResourceRecordType.PTR);
        Assert.Equal(DnsResponseCode.NoError, top.RCODE);
        Assert.Empty(top.Answer);

        // A real record under the zone still answers as itself.
        DnsPTRRecordData nas = new("nas.home.test");
        server.Server.AuthZoneManager.SetRecord(
            Zone4,
            new DnsResourceRecord("9." + Zone4, DnsResourceRecordType.PTR, DnsClass.IN, 60, nas)
        );
        DnsDatagram real = await server.QueryAsync("9." + Zone4, DnsResourceRecordType.PTR);
        Assert.Equal("nas.home.test", Assert.IsType<DnsPTRRecordData>(Assert.Single(real.Answer).RDATA).Domain);
    }

    /// <summary>
    /// Nothing answers an APP record of another class, so a name under it is a server failure, as upstream answered
    /// for an app that wasn't installed. The record stays in the zone.
    /// </summary>
    [Theory]
    [InlineData("Split Horizon", "SplitHorizon.SimpleAddress")]
    [InlineData("Auto PTR", "AutoPtr.Other")]
    public async Task AnotherClass_IsAServerFailure_AndTheRecordStays(string app, string classPath)
    {
        await using LoopbackServer server = await LoopbackServer.StartAsync();
        const string zone = "other-app.test";
        server.Server.AuthZoneManager.CreatePrimaryZone(zone);
        DnsApplicationRecordData data = new(app, classPath, "{}");
        server.Server.AuthZoneManager.SetRecord(
            zone,
            new DnsResourceRecord("www." + zone, DnsResourceRecordType.APP, DnsClass.IN, 60, data)
        );

        DnsDatagram? response = await server.SendUdpAsync(DnsRequest.For("www." + zone), TimeSpan.FromSeconds(10));

        Assert.NotNull(response);
        Assert.Equal(DnsResponseCode.ServerFailure, response.RCODE);
        Assert.Empty(response.Answer);
        DnsResourceRecord kept = Assert.Single(
            server.Server.AuthZoneManager.GetRecords(zone, "www." + zone, DnsResourceRecordType.APP)
        );
        Assert.Equal(classPath, Assert.IsType<DnsApplicationRecordData>(kept.RDATA).ClassPath);
    }

    [Theory]
    [InlineData("192.0.2.7", """{ "prefix": "h", "suffix": ".x", "ipSeparator": "_" }""", "h192_0_2_7.x")]
    [InlineData("192.0.2.7", "{}", "192027")]
    [InlineData("192.0.2.7", """{ "prefix": null, "suffix": null, "ipSeparator": null }""", "192027")]
    [InlineData("2001:db8::1", """{ "ipSeparator": "-" }""", "2001-0db8-0000-0000-0000-0000-0000-0001")]
    public void TheName_IsThePrefixTheAddressPartsAndTheSuffix(string address, string data, string name)
    {
        Assert.Equal(name, AutoPtrAnswers.TargetOf(IPAddress.Parse(address), data));
    }

    [Fact]
    public void RecordData_MustBeAJsonObject()
    {
        Assert.Null(AutoPtrAnswers.DataProblem("""{ "suffix": ".home" } // with a comment"""));
        Assert.NotNull(AutoPtrAnswers.DataProblem("{broken"));
        Assert.NotNull(AutoPtrAnswers.DataProblem("[]"));
        Assert.NotNull(AutoPtrAnswers.DataProblem(""));
    }

    /// <summary>Makes a reverse zone with the APP record upstream's app asked for.</summary>
    private static void AddAutoPtr(LoopbackServer server, string zone, string data)
    {
        server.Server.AuthZoneManager.CreatePrimaryZone(zone);
        server.Server.AuthZoneManager.SetRecord(
            zone,
            new DnsResourceRecord(
                zone,
                DnsResourceRecordType.APP,
                DnsClass.IN,
                900,
                new DnsApplicationRecordData("Auto PTR", AutoPtrAnswers.ClassPath, data)
            )
        );
    }
}
