using System;
using System.Collections.Generic;
using System.Net;
using System.Threading.Tasks;
using DnsServerCore.Dns.Zones;
using DnsServerCore.Tests.Blocking;
using DnsServerCore.Tests.EndToEnd;
using TechnitiumLibrary.Net;
using TechnitiumLibrary.Net.Dns;
using TechnitiumLibrary.Net.Dns.ResourceRecords;
using Xunit;

namespace DnsServerCore.Tests.Zones;

/// <summary>
/// Two servers on loopback: a secondary zone on one pulls a primary zone from the other, and a
/// NOTIFY makes it pull the change. The primary's own NOTIFY goes to port 53, which a test server
/// can't listen on, so the test client sends the NOTIFY from loopback, the primary's address.
/// </summary>
public sealed class SecondaryZoneTests
{
    [Theory]
    [InlineData("secondary.test", false)]
    [InlineData("secondary-tsig.test", true)]
    public async Task SecondaryZone_CopiesThePrimaryAndPullsAChangeAfterNotify(string zone, bool useTsig)
    {
        await using LoopbackServer primary = await LoopbackServer.StartAsync();
        await using LoopbackServer secondary = await LoopbackServer.StartAsync();

        AuthZoneInfo primaryZone = primary.Server.AuthZoneManager.CreatePrimaryZone(zone, false)
            ?? throw new InvalidOperationException("Zone exists.");
        primaryZone.Notify = AuthZoneNotify.None;
        primaryZone.ZoneTransfer = AuthZoneTransfer.UseSpecifiedNetworkACL;
        primaryZone.ZoneTransferNetworkACL = [NetworkAccessControl.Parse("127.0.0.0/8")];
        primary.Server.AuthZoneManager.SetRecord(zone, Address("host." + zone, "192.0.2.1"));

        string? keyName = null;
        if (useTsig)
        {
            keyName = ZoneTransferTests.KeyName;
            Dictionary<string, TsigKey> keys = new() { [keyName] = ZoneTransferTests.Key };
            primary.Server.TsigKeys = keys;
            secondary.Server.TsigKeys = keys;
            primaryZone.ZoneTransferTsigKeyNames = new HashSet<string> { keyName };
        }

        AuthZoneInfo? secondaryZone = await secondary.Server.AuthZoneManager.CreateSecondaryZoneAsync(
            zone,
            [new NameServerAddress(primary.EndPoints[0], DnsTransportProtocol.Tcp)],
            DnsTransportProtocol.Tcp,
            keyName
        );
        Assert.NotNull(secondaryZone);
        Assert.Equal(AuthZoneType.Secondary, secondaryZone.Type);

        // A new secondary zone counts as expired, and answers no queries, until its first refresh ends.
        await DnsRequest.WaitUntilAsync(
            () => !secondaryZone.IsExpired
                && secondary.Server.AuthZoneManager.GetRecords(zone, "host." + zone, DnsResourceRecordType.A).Count == 1,
            "the first transfer"
        );
        Assert.Equal(RecordEditTests.SerialOf(primary.Server, zone), RecordEditTests.SerialOf(secondary.Server, zone));

        DnsDatagram answer = await secondary.QueryAsync("host." + zone, protocol: DnsTransportProtocol.Tcp);
        Assert.True(answer.AuthoritativeAnswer);
        Assert.Equal(IPAddress.Parse("192.0.2.1"), ResolutionTests.AddressOf(Assert.Single(answer.Answer)));

        primary.Server.AuthZoneManager.SetRecord(zone, Address("added." + zone, "192.0.2.2"));
        uint changedSerial = RecordEditTests.SerialOf(primary.Server, zone);

        DnsDatagram notifyResponse = await secondary.ClientFor().RawResolveAsync(
            Notify(zone, primary.Server.AuthZoneManager.GetRecords(zone, zone, DnsResourceRecordType.SOA)[0]),
            TestContext.Current.CancellationToken
        );
        Assert.Equal(DnsResponseCode.NoError, notifyResponse.RCODE);

        await DnsRequest.WaitUntilAsync(
            () => RecordEditTests.SerialOf(secondary.Server, zone) == changedSerial
                && secondary.Server.AuthZoneManager.GetRecords(zone, "added." + zone, DnsResourceRecordType.A).Count == 1,
            "the transfer after NOTIFY"
        );
        Assert.Single(secondary.Server.AuthZoneManager.GetRecords(zone, "host." + zone, DnsResourceRecordType.A));
    }

    [Fact]
    public async Task NotifyForAZoneThatIsNotSecondary_IsRefused()
    {
        await using LoopbackServer server = await LoopbackServer.StartAsync();
        server.Server.AuthZoneManager.CreatePrimaryZone("notify-primary.test", false);
        DnsResourceRecord soa = server.Server.AuthZoneManager.GetRecords(
            "notify-primary.test",
            "notify-primary.test",
            DnsResourceRecordType.SOA
        )[0];

        DnsDatagram onPrimary = await server.ClientFor().RawResolveAsync(
            Notify("notify-primary.test", soa),
            TestContext.Current.CancellationToken
        );

        Assert.Equal(DnsResponseCode.Refused, onPrimary.RCODE);
    }

    private static DnsResourceRecord Address(string name, string address) =>
        new(name, DnsResourceRecordType.A, DnsClass.IN, 300, new DnsARecordData(IPAddress.Parse(address)));

    private static DnsDatagram Notify(string zone, DnsResourceRecord soa) =>
        new(
            (ushort)System.Security.Cryptography.RandomNumberGenerator.GetInt32(1, ushort.MaxValue),
            false,
            DnsOpcode.Notify,
            true,
            false,
            false,
            false,
            false,
            false,
            DnsResponseCode.NoError,
            [new DnsQuestionRecord(zone, DnsResourceRecordType.SOA, DnsClass.IN)],
            [soa]
        );
}
