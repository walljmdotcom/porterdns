using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using DnsServerCore.Dns.ResourceRecords;
using DnsServerCore.Dns.Zones;
using DnsServerCore.Tests.EndToEnd;
using TechnitiumLibrary.Net;
using TechnitiumLibrary.Net.Dns;
using TechnitiumLibrary.Net.Dns.ResourceRecords;
using Xunit;

namespace DnsServerCore.Tests.Zones;

/// <summary>
/// AXFR and IXFR from a server on loopback to a test client, with and without a TSIG key.
/// Every test uses its own zone, so the zone transfer settings of one don't reach another.
/// </summary>
public sealed class ZoneTransferTests : IClassFixture<ZoneTransferTests.Running>
{
    internal const string KeyName = "xfr-key";

    internal static readonly TsigKey Key = new(KeyName, Convert.ToBase64String(new byte[32]), TsigAlgorithm.HMAC_SHA256);

    private readonly LoopbackServer _harness;

    public ZoneTransferTests(Running running)
    {
        _harness = running.Harness;
    }

    [Fact]
    public async Task Axfr_SendsEveryEnabledRecordBetweenTwoCopiesOfTheSoa()
    {
        const string zone = "axfr.test";
        CreateZone(zone, AuthZoneTransfer.Allow);
        AddAddress(zone, "host." + zone, "192.0.2.1");
        AddAddress(zone, "off." + zone, "192.0.2.2", disabled: true);

        DnsDatagram response = await TransferAsync(zone, DnsResourceRecordType.AXFR);

        Assert.Equal(DnsResponseCode.NoError, response.RCODE);
        IReadOnlyList<DnsResourceRecord> records = response.Answer;
        Assert.Equal(DnsResourceRecordType.SOA, records[0].Type);
        Assert.Equal(DnsResourceRecordType.SOA, records[^1].Type);
        Assert.Equal(SerialOf(records[0]), RecordEditTests.SerialOf(_harness.Server, zone));
        Assert.Contains(records, static record => record.Type == DnsResourceRecordType.NS);
        DnsResourceRecord host = Assert.Single(records, static record => record.Type == DnsResourceRecordType.A);
        Assert.Equal("host." + zone, host.Name);
    }

    /// <summary>Sent on a raw socket, because <see cref="DnsClient"/> moves an AXFR to TCP by itself.</summary>
    [Fact]
    public async Task AxfrOverUdp_IsAFormatError()
    {
        const string zone = "axfr-udp.test";
        CreateZone(zone, AuthZoneTransfer.Allow);

        DnsDatagram? response = await _harness.SendUdpAsync(
            Transfer.For(zone, DnsResourceRecordType.AXFR),
            TimeSpan.FromSeconds(10)
        );

        Assert.NotNull(response);
        Assert.Equal(DnsResponseCode.FormatError, response.RCODE);
        Assert.Empty(response.Answer);
    }

    /// <summary>
    /// The zone's only name server is the server itself, so "zone name servers" lists no
    /// secondary and the client on loopback is not one of them.
    /// </summary>
    [Theory]
    [InlineData("deny.test", AuthZoneTransfer.Deny, null, DnsResponseCode.Refused)]
    [InlineData("ns-only.test", AuthZoneTransfer.AllowOnlyZoneNameServers, null, DnsResponseCode.Refused)]
    [InlineData("acl-other.test", AuthZoneTransfer.UseSpecifiedNetworkACL, "192.0.2.0/24", DnsResponseCode.Refused)]
    [InlineData("acl-denied.test", AuthZoneTransfer.UseSpecifiedNetworkACL, "!127.0.0.0/8", DnsResponseCode.Refused)]
    [InlineData("acl-loopback.test", AuthZoneTransfer.UseSpecifiedNetworkACL, "127.0.0.0/8", DnsResponseCode.NoError)]
    [InlineData("allow.test", AuthZoneTransfer.Allow, null, DnsResponseCode.NoError)]
    public async Task ZoneTransferSetting_DecidesWhetherTheClientIsRefused(
        string zone,
        AuthZoneTransfer setting,
        string? acl,
        DnsResponseCode expected
    )
    {
        AuthZoneInfo info = CreateZone(zone, setting);
        if (acl is not null)
            info.ZoneTransferNetworkACL = [NetworkAccessControl.Parse(acl)];

        DnsDatagram axfr = await TransferAsync(zone, DnsResourceRecordType.AXFR);
        DnsDatagram ixfr = await TransferAsync(zone, DnsResourceRecordType.IXFR, SoaWithSerial(zone, 0));

        Assert.Equal(expected, axfr.RCODE);
        Assert.Equal(expected, ixfr.RCODE);
        if (expected == DnsResponseCode.Refused)
        {
            Assert.Empty(axfr.Answer);
            Assert.Empty(ixfr.Answer);
        }
    }

    [Fact]
    public async Task TransferOfAZoneTheServerDoesNotHave_IsRefused()
    {
        DnsDatagram response = await TransferAsync("absent.test", DnsResourceRecordType.AXFR);

        Assert.Equal(DnsResponseCode.Refused, response.RCODE);
    }

    [Fact]
    public async Task ZoneRequiringTsig_RefusesAnUnsignedRequestAndAnswersASignedOne()
    {
        const string zone = "tsig.test";
        AuthZoneInfo info = CreateZone(zone, AuthZoneTransfer.Allow);
        info.ZoneTransferTsigKeyNames = new HashSet<string> { KeyName };
        AddAddress(zone, "host." + zone, "192.0.2.1");

        DnsDatagram unsigned = await TransferAsync(zone, DnsResourceRecordType.AXFR);
        DnsDatagram signed = await TransferAsync(zone, DnsResourceRecordType.AXFR, key: Key);

        Assert.Equal(DnsResponseCode.Refused, unsigned.RCODE);
        Assert.Equal(DnsResponseCode.NoError, signed.RCODE);
        Assert.Contains(signed.Answer, static record => record.Type == DnsResourceRecordType.A);
    }

    [Theory]
    [InlineData("other-key", 1)]
    [InlineData(KeyName, 2)]
    public async Task RequestSignedWithAnUnknownKeyOrTheWrongSecret_FailsTsig(string keyName, byte secretByte)
    {
        string zone = "tsig-bad-" + secretByte.ToString(CultureInfo.InvariantCulture) + ".test";
        AuthZoneInfo info = CreateZone(zone, AuthZoneTransfer.Allow);
        info.ZoneTransferTsigKeyNames = new HashSet<string> { KeyName };

        byte[] secret = new byte[32];
        Array.Fill(secret, secretByte);
        TsigKey wrong = new(keyName, Convert.ToBase64String(secret), TsigAlgorithm.HMAC_SHA256);

        DnsClientTsigRequestFailedException failure = await Assert.ThrowsAsync<DnsClientTsigRequestFailedException>(
            () => TransferAsync(zone, DnsResourceRecordType.AXFR, key: wrong)
        );

        Assert.Equal(DnsResponseCode.NotAuth, failure.RCODE);
    }

    [Fact]
    public async Task Ixfr_FromAnOlderSerial_SendsOnlyWhatChangedSinceThen()
    {
        const string zone = "ixfr.test";
        CreateZone(zone, AuthZoneTransfer.Allow);
        AddAddress(zone, "old." + zone, "192.0.2.1");
        uint clientSerial = RecordEditTests.SerialOf(_harness.Server, zone);

        Assert.True(
            _harness.Server.AuthZoneManager.DeleteRecord(
                zone,
                "old." + zone,
                DnsResourceRecordType.A,
                new DnsARecordData(IPAddress.Parse("192.0.2.1"))
            )
        );
        AddAddress(zone, "new." + zone, "192.0.2.2");
        uint currentSerial = RecordEditTests.SerialOf(_harness.Server, zone);

        DnsDatagram response = await TransferAsync(zone, DnsResourceRecordType.IXFR, SoaWithSerial(zone, clientSerial));

        // Current SOA, then the client's SOA and what was deleted, then the current SOA and what was
        // added, then the current SOA again.
        Assert.Equal(DnsResponseCode.NoError, response.RCODE);
        IReadOnlyList<DnsResourceRecord> records = response.Answer;
        Assert.Equal(currentSerial, SerialOf(records[0]));
        Assert.Equal(clientSerial, SerialOf(records[1]));
        Assert.Equal(currentSerial, SerialOf(records[^1]));

        int added = IndexOfSoa(records, currentSerial, from: 1);
        Assert.Equal(["old." + zone], NamesOfA(records.Take(added).Skip(2)));
        Assert.Equal(["new." + zone], NamesOfA(records.Take(records.Count - 1).Skip(added + 1)));
    }

    [Fact]
    public async Task Ixfr_FromTheCurrentSerial_SendsOnlyTheSoa()
    {
        const string zone = "ixfr-current.test";
        CreateZone(zone, AuthZoneTransfer.Allow);
        AddAddress(zone, "host." + zone, "192.0.2.1");
        uint serial = RecordEditTests.SerialOf(_harness.Server, zone);

        DnsDatagram response = await TransferAsync(zone, DnsResourceRecordType.IXFR, SoaWithSerial(zone, serial));

        DnsResourceRecord soa = Assert.Single(response.Answer);
        Assert.Equal(serial, SerialOf(soa));
    }

    [Fact]
    public async Task Ixfr_FromASerialNotInTheHistory_FallsBackToAFullTransfer()
    {
        const string zone = "ixfr-unknown.test";
        CreateZone(zone, AuthZoneTransfer.Allow);
        AddAddress(zone, "host." + zone, "192.0.2.1");

        DnsDatagram response = await TransferAsync(zone, DnsResourceRecordType.IXFR, SoaWithSerial(zone, 90000));

        IReadOnlyList<DnsResourceRecord> records = response.Answer;
        Assert.Equal(2, records.Count(static record => record.Type == DnsResourceRecordType.SOA));
        Assert.Equal(DnsResourceRecordType.SOA, records[0].Type);
        Assert.Equal(DnsResourceRecordType.SOA, records[^1].Type);
        Assert.Equal(["host." + zone], NamesOfA(records));
    }

    internal static uint SerialOf(DnsResourceRecord soa) => ((DnsSOARecordData)soa.RDATA).Serial;

    private static int IndexOfSoa(IReadOnlyList<DnsResourceRecord> records, uint serial, int from)
    {
        for (int i = from; i < records.Count; i++)
        {
            if (records[i].Type == DnsResourceRecordType.SOA && SerialOf(records[i]) == serial)
                return i;
        }

        throw new InvalidOperationException("No SOA with serial " + serial);
    }

    private static List<string> NamesOfA(IEnumerable<DnsResourceRecord> records) =>
        records.Where(static record => record.Type == DnsResourceRecordType.A).Select(static record => record.Name).ToList();

    private AuthZoneInfo CreateZone(string zone, AuthZoneTransfer setting)
    {
        AuthZoneInfo info = _harness.Server.AuthZoneManager.CreatePrimaryZone(zone, false)
            ?? throw new InvalidOperationException("Zone exists: " + zone);
        info.ZoneTransfer = setting;
        info.Notify = AuthZoneNotify.None;
        return info;
    }

    private void AddAddress(string zone, string name, string address, bool disabled = false)
    {
        DnsResourceRecord record = new(name, DnsResourceRecordType.A, DnsClass.IN, 300, new DnsARecordData(IPAddress.Parse(address)));
        if (disabled)
            record.GetAuthGenericRecordInfo().Disabled = true;

        _harness.Server.AuthZoneManager.AddRecord(zone, record);
    }

    private DnsResourceRecord SoaWithSerial(string zone, uint serial)
    {
        IReadOnlyList<DnsResourceRecord> current = _harness.Server.AuthZoneManager.GetRecords(zone, zone, DnsResourceRecordType.SOA);
        DnsSOARecordData soa = (DnsSOARecordData)current[0].RDATA;

        return new DnsResourceRecord(
            zone,
            DnsResourceRecordType.SOA,
            DnsClass.IN,
            current[0].TTL,
            new DnsSOARecordData(soa.PrimaryNameServer, soa.ResponsiblePerson, serial, soa.Refresh, soa.Retry, soa.Expire, soa.Minimum)
        );
    }

    private Task<DnsDatagram> TransferAsync(
        string zone,
        DnsResourceRecordType type,
        DnsResourceRecord? clientSoa = null,
        TsigKey? key = null
    ) => Transfer.RequestAsync(_harness.ClientFor(DnsTransportProtocol.Tcp), zone, type, clientSoa, key);

    public sealed class Running : IAsyncLifetime
    {
        private LoopbackServer? _harness;

        internal LoopbackServer Harness => _harness ?? throw new InvalidOperationException("Not initialized.");

        public async ValueTask InitializeAsync()
        {
            _harness = await LoopbackServer.StartAsync();
            _harness.Server.TsigKeys = new Dictionary<string, TsigKey> { [KeyName] = Key };
        }

        public async ValueTask DisposeAsync()
        {
            if (_harness is not null)
                await _harness.DisposeAsync();
        }
    }
}

/// <summary>Sends one AXFR or IXFR request and joins a reply split across several messages.</summary>
internal static class Transfer
{
    public static async Task<DnsDatagram> RequestAsync(
        DnsClient client,
        string zone,
        DnsResourceRecordType type,
        DnsResourceRecord? clientSoa = null,
        TsigKey? key = null
    )
    {
        DnsDatagram request = For(zone, type, clientSoa);

        DnsDatagram response = key is null
            ? await client.RawResolveAsync(request, TestContext.Current.CancellationToken)
            : await client.TsigResolveAsync(request, key, 300, TestContext.Current.CancellationToken);

        return response.RCODE == DnsResponseCode.NoError && response.Answer.Count > 0 ? response.Join() : response;
    }

    public static DnsDatagram For(string zone, DnsResourceRecordType type, DnsResourceRecord? clientSoa = null) =>
        new(
            (ushort)System.Security.Cryptography.RandomNumberGenerator.GetInt32(1, ushort.MaxValue),
            false,
            DnsOpcode.StandardQuery,
            false,
            false,
            false,
            false,
            false,
            false,
            DnsResponseCode.NoError,
            [new DnsQuestionRecord(zone, type, DnsClass.IN)],
            null,
            clientSoa is null ? null : [clientSoa]
        );
}
