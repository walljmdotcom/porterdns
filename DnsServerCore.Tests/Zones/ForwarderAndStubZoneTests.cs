using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Reflection;
using System.Threading.Tasks;
using DnsServerCore.Dns.ResourceRecords;
using DnsServerCore.Dns.Zones;
using DnsServerCore.Tests.EndToEnd;
using TechnitiumLibrary.Net.Dns;
using TechnitiumLibrary.Net.Dns.ResourceRecords;
using Xunit;

namespace DnsServerCore.Tests.Zones;

/// <summary>
/// Conditional forwarder zones, which send their names to the zone's own forwarders, and stub zones, which copy a
/// zone's NS records from its primary.
/// </summary>
/// <remarks>
/// A stub zone only accepts primaries on port 53 and asks each zone name server on port 53, which a test server
/// can't listen on. The stub test reaches the zone's private refresh step to point it at a loopback primary.
/// </remarks>
public sealed class ForwarderAndStubZoneTests
{
    [Fact]
    public async Task FwdRecord_SendsTheZonesNamesToItsForwarderInsteadOfTheServerDefault()
    {
        await using LoopbackServer server = await LoopbackServer.StartAsync();
        await using FakeUpstream zoneUpstream = new();
        zoneUpstream.SetAddress("app.corp.test", "198.51.100.7");
        CreateForwarderZone(server, "corp.test", Forwarder(zoneUpstream));

        DnsDatagram response = await server.QueryAsync("app.corp.test");

        Assert.Equal(DnsResponseCode.NoError, response.RCODE);
        Assert.Equal(IPAddress.Parse("198.51.100.7"), ResolutionTests.AddressOf(Assert.Single(response.Answer)));
        Assert.Equal(1, zoneUpstream.QueriesFor("app.corp.test"));
        Assert.Equal(0, server.Upstream.QueriesFor("app.corp.test"));
    }

    [Fact]
    public async Task ThisServerForwarder_ResolvesThroughTheServersOwnForwarders()
    {
        await using LoopbackServer server = await LoopbackServer.StartAsync();
        server.Upstream.SetAddress("app.self.test", "198.51.100.8");
        CreateForwarderZone(server, "self.test", "this-server");

        DnsDatagram response = await server.QueryAsync("app.self.test");

        Assert.Equal(IPAddress.Parse("198.51.100.8"), ResolutionTests.AddressOf(Assert.Single(response.Answer)));
        Assert.Equal(1, server.Upstream.QueriesFor("app.self.test"));
    }

    [Fact]
    public async Task RecordInAForwarderZone_IsAnsweredLocallyWithoutForwarding()
    {
        await using LoopbackServer server = await LoopbackServer.StartAsync();
        await using FakeUpstream zoneUpstream = new();
        zoneUpstream.SetAddress("local.mixed.test", "198.51.100.9");
        CreateForwarderZone(server, "mixed.test", Forwarder(zoneUpstream));
        server.Server.AuthZoneManager.SetRecord(
            "mixed.test",
            ZoneConvertAndCloneTests.Address("local.mixed.test", "192.0.2.9")
        );

        DnsDatagram response = await server.QueryAsync("local.mixed.test");

        Assert.Equal(IPAddress.Parse("192.0.2.9"), ResolutionTests.AddressOf(Assert.Single(response.Answer)));
        Assert.Equal(0, zoneUpstream.QueriesFor("local.mixed.test"));
    }

    [Fact]
    public async Task FwdRecordOnASubdomain_SendsThatSubtreeToItsOwnForwarder()
    {
        await using LoopbackServer server = await LoopbackServer.StartAsync();
        await using FakeUpstream zoneUpstream = new();
        await using FakeUpstream labUpstream = new();
        zoneUpstream.SetAddress("www.split.test", "198.51.100.10");
        labUpstream.SetAddress("box.lab.split.test", "198.51.100.11");
        CreateForwarderZone(server, "split.test", Forwarder(zoneUpstream));
        server.Server.AuthZoneManager.SetRecord("split.test", new DnsResourceRecord(
            "lab.split.test",
            DnsResourceRecordType.FWD,
            DnsClass.IN,
            0,
            new DnsForwarderRecordData(DnsTransportProtocol.Udp, Forwarder(labUpstream), false,
                DnsForwarderRecordProxyType.DefaultProxy, null, 0, null, null, 0)
        ));

        DnsDatagram www = await server.QueryAsync("www.split.test");
        DnsDatagram box = await server.QueryAsync("box.lab.split.test");

        Assert.Equal(IPAddress.Parse("198.51.100.10"), ResolutionTests.AddressOf(Assert.Single(www.Answer)));
        Assert.Equal(IPAddress.Parse("198.51.100.11"), ResolutionTests.AddressOf(Assert.Single(box.Answer)));
        Assert.Equal(0, zoneUpstream.QueriesFor("box.lab.split.test"));
        Assert.Equal(0, labUpstream.QueriesFor("www.split.test"));
    }

    [Fact]
    public async Task StubZone_WithAPrimaryOffPort53_IsRefused()
    {
        await using LoopbackServer server = await LoopbackServer.StartAsync();

        ArgumentException refused = await Assert.ThrowsAsync<ArgumentException>(
            () => server.Server.AuthZoneManager.CreateStubZoneAsync(
                "stub-port.test",
                [new NameServerAddress(server.EndPoints[0], DnsTransportProtocol.Udp)]
            )
        );

        Assert.Contains("port 53", refused.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// With no primary given, the zone asks the server's own resolver for the SOA. It can't reach a name server
    /// on port 53, so it stays expired, holds no NS records, and its names go to the server's forwarder. The zone
    /// is under .example because the server answers names under .test itself once no zone claims them.
    /// </summary>
    [Fact]
    public async Task StubZoneThatCannotRefresh_StaysExpiredAndItsNamesAreForwarded()
    {
        const string zone = "stub-expired.example";
        await using LoopbackServer server = await LoopbackServer.StartAsync();
        server.Upstream.SetAddress("host." + zone, "198.51.100.12");

        AuthZoneInfo? info = await server.Server.AuthZoneManager.CreateStubZoneAsync(
            zone,
            (IReadOnlyList<NameServerAddress>?)null,
            ignoreSoaFailure: true
        );

        Assert.NotNull(info);
        Assert.Equal(AuthZoneType.Stub, info.Type);
        Assert.True(info.IsExpired);
        Assert.Empty(server.Server.AuthZoneManager.GetRecords(zone, zone, DnsResourceRecordType.NS));

        DnsDatagram response = await server.QueryAsync("host." + zone);
        Assert.Equal(1, server.Upstream.QueriesFor("host." + zone));
        Assert.Equal(IPAddress.Parse("198.51.100.12"), ResolutionTests.AddressOf(Assert.Single(response.Answer)));
    }

    [Fact]
    public async Task StubZoneRefresh_CopiesThePrimarysSoaAndNsWithGlue()
    {
        const string zone = "stubbed.test";
        await using LoopbackServer primary = await LoopbackServer.StartAsync();
        await using LoopbackServer stub = await LoopbackServer.StartAsync();

        AuthZoneInfo primaryZone = primary.Server.AuthZoneManager.CreatePrimaryZone(zone, false)
            ?? throw new InvalidOperationException("Zone exists.");
        primaryZone.Notify = AuthZoneNotify.None;
        primary.Server.AuthZoneManager.SetRecord(
            zone,
            new DnsResourceRecord(zone, DnsResourceRecordType.NS, DnsClass.IN, 3600, new DnsNSRecordData("ns1." + zone))
        );
        primary.Server.AuthZoneManager.SetRecord(zone, ZoneConvertAndCloneTests.Address("ns1." + zone, "192.0.2.53"));
        uint primarySerial = RecordEditTests.SerialOf(primary.Server, zone);

        AuthZoneInfo info = await stub.Server.AuthZoneManager.CreateStubZoneAsync(
            zone,
            (IReadOnlyList<NameServerAddress>?)null,
            ignoreSoaFailure: true
        ) ?? throw new InvalidOperationException("Zone exists.");

        bool refreshed = await RefreshStubAsync(
            info,
            new NameServerAddress(primary.EndPoints[0], DnsTransportProtocol.Udp)
        );

        Assert.True(refreshed);
        Assert.Equal(primarySerial, RecordEditTests.SerialOf(stub.Server, zone));
        DnsResourceRecord ns = Assert.Single(
            stub.Server.AuthZoneManager.GetRecords(zone, zone, DnsResourceRecordType.NS)
        );
        Assert.Equal("ns1." + zone, ((DnsNSRecordData)ns.RDATA).NameServer);
        DnsResourceRecord glue = Assert.Single(ns.GetAuthNSRecordInfo().GlueRecords ?? []);
        Assert.Equal(IPAddress.Parse("192.0.2.53"), ResolutionTests.AddressOf(glue));
        Assert.Empty(stub.Server.AuthZoneManager.GetRecords(zone, "ns1." + zone, DnsResourceRecordType.A));
    }

    private static string Forwarder(FakeUpstream upstream) =>
        "127.0.0.1:" + upstream.EndPoint.Port.ToString(CultureInfo.InvariantCulture);

    private static void CreateForwarderZone(LoopbackServer server, string zone, string forwarder)
    {
        AuthZoneInfo? info = server.Server.AuthZoneManager.CreateForwarderZone(
            zone,
            DnsTransportProtocol.Udp,
            forwarder,
            false,
            DnsForwarderRecordProxyType.DefaultProxy,
            null,
            0,
            null,
            null,
            null
        );
        Assert.NotNull(info);
    }

    /// <summary>
    /// Runs the stub zone's private refresh against one name server. The zone's timer only asks name servers
    /// on port 53, so this is the only way to point a refresh at a test server.
    /// </summary>
    private static Task<bool> RefreshStubAsync(AuthZoneInfo info, NameServerAddress nameServer)
    {
        MethodInfo refresh = typeof(StubZone).GetMethod(
            "RefreshZoneAsync",
            BindingFlags.NonPublic | BindingFlags.Instance
        ) ?? throw new InvalidOperationException("StubZone no longer has RefreshZoneAsync.");

        if (refresh.Invoke(info.ApexZone, [new List<NameServerAddress> { nameServer }]) is not Task<bool> task)
            throw new InvalidOperationException("RefreshZoneAsync no longer returns Task<bool>.");

        return task;
    }
}
