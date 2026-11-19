using System;
using System.Net;
using System.Threading.Tasks;
using DnsServerCore.Dns.Zones;
using DnsServerCore.Tests.Blocking;
using DnsServerCore.Tests.EndToEnd;
using TechnitiumLibrary.Net.Dns.ResourceRecords;
using Xunit;

namespace DnsServerCore.Tests.Zones;

/// <summary>
/// The NOTIFY a primary zone sends after a change. It always goes to port 53, which a test server can't listen on,
/// so these tests send it to 127.0.0.2, where nothing answers, and check the zone records the name server it
/// failed to reach. The secondary's side of NOTIFY is in <see cref="SecondaryZoneTests"/>.
/// </summary>
public sealed class NotifyTests
{
    internal const string Unanswered = "127.0.0.2";

    /// <summary>
    /// A change waits 5 seconds before notifying, and an unanswered NOTIFY is tried for up to 30 more.
    /// </summary>
    internal static readonly TimeSpan NotifyFailure = TimeSpan.FromSeconds(90);

    [Fact]
    public async Task ChangeToAZoneNotifyingSpecifiedServers_NotifiesThem()
    {
        const string zone = "notify-specified.test";
        await using LoopbackServer server = await LoopbackServer.StartAsync();
        AuthZoneInfo info = server.Server.AuthZoneManager.CreatePrimaryZone(zone, false)
            ?? throw new InvalidOperationException("Zone exists.");
        info.Notify = AuthZoneNotify.SpecifiedNameServers;
        info.NotifyNameServers = [IPAddress.Parse(Unanswered)];

        server.Server.AuthZoneManager.SetRecord(zone, ZoneConvertAndCloneTests.Address("host." + zone, "192.0.2.1"));

        await DnsRequest.WaitUntilAsync(
            () => Array.IndexOf(info.NotifyFailed, Unanswered) >= 0,
            "the NOTIFY to " + Unanswered + " to fail",
            NotifyFailure
        );
    }
}

/// <summary>
/// The other <see cref="NotifyTests"/> case, in its own class so the two 35-second waits run in parallel.
/// </summary>
public sealed class NotifyZoneNameServersTests
{
    private const string Unanswered = NotifyTests.Unanswered;

    [Fact]
    public async Task ChangeToAZoneNotifyingItsNameServers_NotifiesEveryNameServerButThePrimary()
    {
        const string zone = "notify-ns.test";
        await using LoopbackServer server = await LoopbackServer.StartAsync();
        AuthZoneInfo info = server.Server.AuthZoneManager.CreatePrimaryZone(zone, false)
            ?? throw new InvalidOperationException("Zone exists.");
        info.Notify = AuthZoneNotify.ZoneNameServers;
        DnsResourceRecord soa = server.Server.AuthZoneManager.GetRecords(zone, zone, DnsResourceRecordType.SOA)[0];
        string primary = ((DnsSOARecordData)soa.RDATA).PrimaryNameServer;

        server.Server.AuthZoneManager.SetRecord(zone, ZoneConvertAndCloneTests.Address("ns2." + zone, Unanswered));
        server.Server.AuthZoneManager.AddRecord(
            zone,
            new DnsResourceRecord(zone, DnsResourceRecordType.NS, DnsClass.IN, 3600, new DnsNSRecordData("ns2." + zone))
        );

        await DnsRequest.WaitUntilAsync(
            () => Array.IndexOf(info.NotifyFailed, "ns2." + zone) >= 0,
            "the NOTIFY to ns2." + zone + " to fail",
            NotifyTests.NotifyFailure
        );
        Assert.DoesNotContain(primary, info.NotifyFailed);
    }
}
