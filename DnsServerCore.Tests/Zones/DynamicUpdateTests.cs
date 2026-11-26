using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using DnsServerCore.Dns.ResourceRecords;
using DnsServerCore.Dns.ZoneManagers;
using DnsServerCore.Dns.Zones;
using DnsServerCore.Tests.EndToEnd;
using TechnitiumLibrary.Net;
using TechnitiumLibrary.Net.Dns;
using TechnitiumLibrary.Net.Dns.ResourceRecords;
using Xunit;

namespace DnsServerCore.Tests.Zones;

/// <summary>
/// RFC 2136 dynamic updates sent to a server on loopback: the zone's update policy, TSIG security policies, the
/// prerequisite section, and the update section's adds and deletes. Every test uses its own zone.
/// </summary>
public sealed class DynamicUpdateTests : IClassFixture<DynamicUpdateTests.Running>
{
    private const string KeyName = "update-key";

    private static readonly TsigKey Key = new(KeyName, Convert.ToBase64String(new byte[32]), TsigAlgorithm.HMAC_SHA256);

    private readonly LoopbackServer _harness;

    public DynamicUpdateTests(Running running)
    {
        _harness = running.Harness;
    }

    private AuthZoneManager Zones => _harness.Server.AuthZoneManager;

    /// <summary>
    /// The zone's only name server is the server itself, so "zone name servers" lists no secondary and the client
    /// on loopback is not one of them.
    /// </summary>
    [Theory]
    [InlineData("upd-deny.test", AuthZoneUpdate.Deny, null, DnsResponseCode.Refused)]
    [InlineData("upd-allow.test", AuthZoneUpdate.Allow, null, DnsResponseCode.NoError)]
    [InlineData("upd-ns-only.test", AuthZoneUpdate.AllowOnlyZoneNameServers, null, DnsResponseCode.Refused)]
    [InlineData("upd-acl-in.test", AuthZoneUpdate.UseSpecifiedNetworkACL, "127.0.0.0/8", DnsResponseCode.NoError)]
    [InlineData("upd-acl-out.test", AuthZoneUpdate.UseSpecifiedNetworkACL, "192.0.2.0/24", DnsResponseCode.Refused)]
    [InlineData("upd-acl-denied.test", AuthZoneUpdate.UseSpecifiedNetworkACL, "!127.0.0.0/8", DnsResponseCode.Refused)]
    [InlineData("upd-both.test", AuthZoneUpdate.AllowZoneNameServersAndUseSpecifiedNetworkACL, "127.0.0.0/8",
        DnsResponseCode.NoError)]
    public async Task UpdatePolicy_DecidesWhetherAnAddIsApplied(
        string zone,
        AuthZoneUpdate policy,
        string? acl,
        DnsResponseCode expected
    )
    {
        AuthZoneInfo info = CreateZone(zone, policy);
        if (acl is not null)
            info.UpdateNetworkACL = [NetworkAccessControl.Parse(acl)];

        DnsDatagram response = await UpdateAsync(zone, updates: [Address("new." + zone, "192.0.2.10")]);

        Assert.Equal(expected, response.RCODE);
        Assert.Equal(DnsOpcode.Update, response.OPCODE);
        int added = Zones.GetRecords(zone, "new." + zone, DnsResourceRecordType.A).Count;
        Assert.Equal(expected == DnsResponseCode.NoError ? 1 : 0, added);
    }

    [Fact]
    public async Task SecurityPolicy_NeedsTheKeyAndLimitsNamesAndTypes()
    {
        const string zone = "upd-policy.test";
        AuthZoneInfo info = CreateZone(zone, AuthZoneUpdate.Allow);
        info.UpdateSecurityPolicies =
            new Dictionary<string, IReadOnlyDictionary<string, IReadOnlyList<DnsResourceRecordType>>>
        {
            [KeyName] = new Dictionary<string, IReadOnlyList<DnsResourceRecordType>>
            {
                ["*." + zone] = [DnsResourceRecordType.A],
                [zone] = [DnsResourceRecordType.TXT],
            },
        };

        DnsDatagram unsigned = await UpdateAsync(zone, updates: [Address("a." + zone, "192.0.2.1")]);
        DnsDatagram signedA = await UpdateAsync(zone, updates: [Address("a." + zone, "192.0.2.1")], key: Key);
        DnsDatagram signedWrongType = await UpdateAsync(zone, updates: [Txt("b." + zone, "no")], key: Key);
        DnsDatagram signedApexTxt = await UpdateAsync(zone, updates: [Txt(zone, "yes")], key: Key);
        DnsDatagram signedApexA = await UpdateAsync(zone, updates: [Address(zone, "192.0.2.2")], key: Key);

        Assert.Equal(DnsResponseCode.Refused, unsigned.RCODE);
        Assert.Equal(DnsResponseCode.NoError, signedA.RCODE);
        Assert.Equal(DnsResponseCode.Refused, signedWrongType.RCODE);
        Assert.Equal(DnsResponseCode.NoError, signedApexTxt.RCODE);
        Assert.Equal(DnsResponseCode.Refused, signedApexA.RCODE);
        Assert.Single(Zones.GetRecords(zone, "a." + zone, DnsResourceRecordType.A));
        Assert.Empty(Zones.GetRecords(zone, "b." + zone, DnsResourceRecordType.TXT));
        Assert.Empty(Zones.GetRecords(zone, zone, DnsResourceRecordType.A));

        DnsResourceRecord added = Zones.GetRecords(zone, "a." + zone, DnsResourceRecordType.A)[0];
        Assert.StartsWith("Via Dynamic Updates (RFC 2136) using key '" + KeyName + "' from '127.0.0.1:",
            added.GetAuthGenericRecordInfo().Comments, StringComparison.Ordinal);
    }

    [Fact]
    public async Task UpdateSignedWithTheWrongSecret_FailsTsigAndChangesNothing()
    {
        const string zone = "upd-bad-key.test";
        CreateZone(zone, AuthZoneUpdate.Allow);
        byte[] secret = new byte[32];
        Array.Fill(secret, (byte)7);
        TsigKey wrong = new(KeyName, Convert.ToBase64String(secret), TsigAlgorithm.HMAC_SHA256);

        DnsClientTsigRequestFailedException failure = await Assert.ThrowsAsync<DnsClientTsigRequestFailedException>(
            () => UpdateAsync(zone, updates: [Address("new." + zone, "192.0.2.10")], key: wrong)
        );

        Assert.Equal(DnsResponseCode.NotAuth, failure.RCODE);
        Assert.Empty(Zones.GetRecords(zone, "new." + zone, DnsResourceRecordType.A));
    }

    [Fact]
    public async Task AddThenDeleteOneRrThenTheRRsetThenTheName_EachBumpsTheSerial()
    {
        const string zone = "upd-edit.test";
        string name = "item." + zone;
        CreateZone(zone, AuthZoneUpdate.Allow);
        uint serial = RecordEditTests.SerialOf(_harness.Server, zone);

        DnsResourceRecord[] adds =
            [Address(name, "192.0.2.1"), Address(name, "192.0.2.2"), Address(name, "192.0.2.3"), Txt(name, "label")];
        Assert.Equal(DnsResponseCode.NoError, (await UpdateAsync(zone, updates: adds)).RCODE);
        Assert.Equal(3, Zones.GetRecords(zone, name, DnsResourceRecordType.A).Count);
        Assert.True(RecordEditTests.SerialOf(_harness.Server, zone) > serial);
        Assert.StartsWith(
            "Via Dynamic Updates (RFC 2136) from '127.0.0.1:",
            Zones.GetRecords(zone, name, DnsResourceRecordType.A)[0].GetAuthGenericRecordInfo().Comments,
            StringComparison.Ordinal
        );

        serial = RecordEditTests.SerialOf(_harness.Server, zone);
        DnsARecordData second = new(IPAddress.Parse("192.0.2.2"));
        DnsResourceRecord[] deleteOne = [Delete(name, DnsResourceRecordType.A, DnsClass.NONE, second)];
        Assert.Equal(DnsResponseCode.NoError, (await UpdateAsync(zone, updates: deleteOne)).RCODE);
        Assert.Equal(["192.0.2.1", "192.0.2.3"], Addresses(zone, name));
        Assert.True(RecordEditTests.SerialOf(_harness.Server, zone) > serial);

        DnsResourceRecord[] deleteRRset = [Delete(name, DnsResourceRecordType.A, DnsClass.ANY)];
        Assert.Equal(DnsResponseCode.NoError, (await UpdateAsync(zone, updates: deleteRRset)).RCODE);
        Assert.Empty(Zones.GetRecords(zone, name, DnsResourceRecordType.A));
        Assert.Single(Zones.GetRecords(zone, name, DnsResourceRecordType.TXT));

        DnsResourceRecord[] deleteName = [Delete(name, DnsResourceRecordType.ANY, DnsClass.ANY)];
        Assert.Equal(DnsResponseCode.NoError, (await UpdateAsync(zone, updates: deleteName)).RCODE);
        Assert.False(Zones.NameExists(zone, name));
    }

    [Fact]
    public async Task DeletesAtTheApex_LeaveTheSoaAndTheLastNs()
    {
        const string zone = "upd-apex.test";
        CreateZone(zone, AuthZoneUpdate.Allow);
        Zones.SetRecord(zone, Txt(zone, "apex"));
        DnsResourceRecord ns = Assert.Single(Zones.GetRecords(zone, zone, DnsResourceRecordType.NS));

        DnsDatagram response = await UpdateAsync(zone, updates:
        [
            Delete(zone, DnsResourceRecordType.ANY, DnsClass.ANY),
            Delete(zone, DnsResourceRecordType.NS, DnsClass.ANY),
            Delete(zone, DnsResourceRecordType.SOA, DnsClass.ANY),
            Delete(zone, DnsResourceRecordType.NS, DnsClass.NONE, ns.RDATA),
        ]);

        Assert.Equal(DnsResponseCode.NoError, response.RCODE);
        Assert.Empty(Zones.GetRecords(zone, zone, DnsResourceRecordType.TXT));
        Assert.Single(Zones.GetRecords(zone, zone, DnsResourceRecordType.SOA));
        Assert.Single(Zones.GetRecords(zone, zone, DnsResourceRecordType.NS));
    }

    [Fact]
    public async Task CnameAndOtherDataAtOneName_TheLaterAddIsSkippedSilently()
    {
        const string zone = "upd-cname.test";
        CreateZone(zone, AuthZoneUpdate.Allow);
        Zones.SetRecord(zone, Address("host." + zone, "192.0.2.1"));
        Zones.SetRecord(zone, new DnsResourceRecord("alias." + zone, DnsResourceRecordType.CNAME, DnsClass.IN, 300,
            new DnsCNAMERecordData("host." + zone)));

        DnsDatagram response = await UpdateAsync(zone, updates:
        [
            new DnsResourceRecord("host." + zone, DnsResourceRecordType.CNAME, DnsClass.IN, 300,
                new DnsCNAMERecordData("elsewhere.example")),
            Address("alias." + zone, "192.0.2.2"),
        ]);

        Assert.Equal(DnsResponseCode.NoError, response.RCODE);
        Assert.Empty(Zones.GetRecords(zone, "host." + zone, DnsResourceRecordType.CNAME));
        Assert.Empty(Zones.GetRecords(zone, "alias." + zone, DnsResourceRecordType.A));
    }

    /// <summary>
    /// The zone holds host with one A record. The prerequisite fails, so the add in the same message is not
    /// applied.
    /// </summary>
    [Theory]
    [InlineData("name-in-use", DnsResponseCode.NxDomain)]
    [InlineData("name-not-in-use", DnsResponseCode.YXDomain)]
    [InlineData("rrset-exists", DnsResponseCode.NXRRSet)]
    [InlineData("rrset-absent", DnsResponseCode.YXRRSet)]
    [InlineData("rrset-equals", DnsResponseCode.NXRRSet)]
    [InlineData("rrset-equals-count", DnsResponseCode.NXRRSet)]
    [InlineData("ttl-not-zero", DnsResponseCode.FormatError)]
    [InlineData("outside-zone", DnsResponseCode.NotZone)]
    public async Task FailingPrerequisite_ReturnsItsCodeAndAppliesNothing(string kind, DnsResponseCode expected)
    {
        string zone = "upd-" + kind + ".test";
        CreatePrerequisiteZone(zone);
        DnsARecordData other = new(IPAddress.Parse("192.0.2.99"));

        DnsResourceRecord[] prerequisites = kind switch
        {
            "name-in-use" => [Condition("missing." + zone, DnsResourceRecordType.ANY, DnsClass.ANY)],
            "name-not-in-use" => [Condition("host." + zone, DnsResourceRecordType.ANY, DnsClass.NONE)],
            "rrset-exists" => [Condition("host." + zone, DnsResourceRecordType.TXT, DnsClass.ANY)],
            "rrset-absent" => [Condition("host." + zone, DnsResourceRecordType.A, DnsClass.NONE)],
            "rrset-equals" => [Condition("host." + zone, DnsResourceRecordType.A, DnsClass.IN, other)],
            "rrset-equals-count" =>
            [
                Condition("host." + zone, DnsResourceRecordType.A, DnsClass.IN, HostData),
                Condition("host." + zone, DnsResourceRecordType.A, DnsClass.IN, other),
            ],
            "ttl-not-zero" => [new DnsResourceRecord(zone, DnsResourceRecordType.ANY, DnsClass.ANY, 60, Empty())],
            "outside-zone" => [Condition("other.example", DnsResourceRecordType.ANY, DnsClass.ANY)],
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };

        DnsDatagram response = await UpdateAsync(zone, prerequisites, [Address("added." + zone, "192.0.2.50")]);

        Assert.Equal(expected, response.RCODE);
        Assert.Empty(Zones.GetRecords(zone, "added." + zone, DnsResourceRecordType.A));
    }

    [Fact]
    public async Task PrerequisitesThatHold_LetTheUpdateThrough()
    {
        const string zone = "upd-all-hold.test";
        CreatePrerequisiteZone(zone);

        DnsDatagram response = await UpdateAsync(
            zone,
            prerequisites:
            [
                Condition("host." + zone, DnsResourceRecordType.ANY, DnsClass.ANY),
                Condition("missing." + zone, DnsResourceRecordType.ANY, DnsClass.NONE),
                Condition("host." + zone, DnsResourceRecordType.A, DnsClass.ANY),
                Condition("host." + zone, DnsResourceRecordType.TXT, DnsClass.NONE),
                Condition("host." + zone, DnsResourceRecordType.A, DnsClass.IN, HostData),
            ],
            updates: [Address("added." + zone, "192.0.2.50")]
        );

        Assert.Equal(DnsResponseCode.NoError, response.RCODE);
        Assert.Single(Zones.GetRecords(zone, "added." + zone, DnsResourceRecordType.A));
    }

    /// <summary>
    /// Records current behavior: prerequisites are checked before the update policy, in RFC 2136's order, so a
    /// client the zone refuses still learns from the answer code whether a name exists.
    /// </summary>
    [Fact]
    public async Task RefusedClient_StillGetsThePrerequisiteResult_RecordsCurrentBehavior()
    {
        const string zone = "upd-probe.test";
        CreateZone(zone, AuthZoneUpdate.Deny);
        Zones.SetRecord(zone, Address("host." + zone, "192.0.2.1"));

        DnsDatagram missing = await UpdateAsync(zone,
            prerequisites: [Condition("missing." + zone, DnsResourceRecordType.ANY, DnsClass.ANY)]);
        DnsDatagram present = await UpdateAsync(zone,
            prerequisites: [Condition("host." + zone, DnsResourceRecordType.ANY, DnsClass.ANY)]);

        Assert.Equal(DnsResponseCode.NxDomain, missing.RCODE);
        Assert.Equal(DnsResponseCode.Refused, present.RCODE);
    }

    /// <summary>A secondary zone checks its own policy, then hands the update to its primary.</summary>
    [Fact]
    public async Task UpdateSentToASecondary_IsForwardedToThePrimary()
    {
        const string zone = "upd-secondary.test";
        await using LoopbackServer primary = await LoopbackServer.StartAsync();
        AuthZoneInfo primaryZone = primary.Server.AuthZoneManager.CreatePrimaryZone(zone, false)
            ?? throw new InvalidOperationException("Zone exists.");
        primaryZone.Notify = AuthZoneNotify.None;
        primaryZone.Update = AuthZoneUpdate.Allow;
        primaryZone.ZoneTransfer = AuthZoneTransfer.Allow;

        AuthZoneInfo secondaryZone = await Zones.CreateSecondaryZoneAsync(
            zone,
            [new NameServerAddress(primary.EndPoints[0], DnsTransportProtocol.Tcp)],
            DnsTransportProtocol.Tcp
        ) ?? throw new InvalidOperationException("Zone exists.");

        DnsDatagram refused = await UpdateAsync(zone, updates: [Address("fwd." + zone, "192.0.2.60")]);
        secondaryZone.Update = AuthZoneUpdate.Allow;
        DnsDatagram forwarded = await UpdateAsync(zone, updates: [Address("fwd." + zone, "192.0.2.60")]);

        Assert.Equal(DnsResponseCode.Refused, refused.RCODE);
        Assert.Equal(DnsResponseCode.NoError, forwarded.RCODE);
        Assert.Single(primary.Server.AuthZoneManager.GetRecords(zone, "fwd." + zone, DnsResourceRecordType.A));
    }

    [Fact]
    public async Task UpdateForAZoneTheServerDoesNotHave_IsNotAuth()
    {
        DnsDatagram response = await UpdateAsync(
            "upd-absent.example",
            updates: [Address("x.upd-absent.example", "192.0.2.1")]
        );

        Assert.Equal(DnsResponseCode.NotAuth, response.RCODE);
    }

    [Fact]
    public async Task UpdateWhoseZoneQuestionIsNotSoa_IsAFormatError()
    {
        const string zone = "upd-formerr.test";
        CreateZone(zone, AuthZoneUpdate.Allow);

        DnsDatagram response = await UpdateAsync(zone, updates: [Address("x." + zone, "192.0.2.1")],
            questionType: DnsResourceRecordType.A);

        Assert.Equal(DnsResponseCode.FormatError, response.RCODE);
        Assert.Empty(Zones.GetRecords(zone, "x." + zone, DnsResourceRecordType.A));
    }

    /// <summary>The data of host's one A record in a prerequisite test zone.</summary>
    private static DnsARecordData HostData => new(IPAddress.Parse("192.0.2.1"));

    private static DnsUnknownRecordData Empty() => new DnsUnknownRecordData([]);

    /// <summary>A prerequisite: TTL 0, and no data unless the condition compares values.</summary>
    private static DnsResourceRecord Condition(
        string name,
        DnsResourceRecordType type,
        DnsClass @class,
        DnsResourceRecordData? data = null
    ) => new(name, type, @class, 0, data ?? Empty());

    private static DnsResourceRecord Address(string name, string address) =>
        new(name, DnsResourceRecordType.A, DnsClass.IN, 300, new DnsARecordData(IPAddress.Parse(address)));

    private static DnsResourceRecord Txt(string name, string text) =>
        new(name, DnsResourceRecordType.TXT, DnsClass.IN, 300, new DnsTXTRecordData(text));

    private static DnsResourceRecord Delete(
        string name,
        DnsResourceRecordType type,
        DnsClass @class,
        DnsResourceRecordData? data = null
    ) => new(name, type, @class, 0, data ?? Empty());

    private AuthZoneInfo CreateZone(string zone, AuthZoneUpdate policy)
    {
        AuthZoneInfo info = Zones.CreatePrimaryZone(zone, false)
            ?? throw new InvalidOperationException("Zone exists: " + zone);
        info.Notify = AuthZoneNotify.None;
        info.Update = policy;
        return info;
    }

    /// <summary>A zone holding host with one A record and nothing else, open to updates.</summary>
    private void CreatePrerequisiteZone(string zone)
    {
        CreateZone(zone, AuthZoneUpdate.Allow);
        Zones.SetRecord(zone, Address("host." + zone, "192.0.2.1"));
    }

    private string[] Addresses(string zone, string name) =>
        Zones.GetRecords(zone, name, DnsResourceRecordType.A)
            .Select(static record => ((DnsARecordData)record.RDATA).Address.ToString())
            .Order()
            .ToArray();

    private Task<DnsDatagram> UpdateAsync(
        string zone,
        IReadOnlyList<DnsResourceRecord>? prerequisites = null,
        IReadOnlyList<DnsResourceRecord>? updates = null,
        TsigKey? key = null,
        DnsResourceRecordType questionType = DnsResourceRecordType.SOA
    )
    {
        DnsDatagram request = new(
            (ushort)System.Security.Cryptography.RandomNumberGenerator.GetInt32(1, ushort.MaxValue),
            false,
            DnsOpcode.Update,
            false,
            false,
            false,
            false,
            false,
            false,
            DnsResponseCode.NoError,
            [new DnsQuestionRecord(zone, questionType, DnsClass.IN)],
            prerequisites,
            updates
        );

        DnsClient client = _harness.ClientFor(DnsTransportProtocol.Tcp);
        return key is null
            ? client.RawResolveAsync(request, TestContext.Current.CancellationToken)
            : client.TsigResolveAsync(request, key, 300, TestContext.Current.CancellationToken);
    }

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
