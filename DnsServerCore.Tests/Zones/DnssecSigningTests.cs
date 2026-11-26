using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Threading.Tasks;
using DnsServerCore.Dns;
using DnsServerCore.Dns.Dnssec;
using DnsServerCore.Dns.ZoneManagers;
using DnsServerCore.Dns.Zones;
using DnsServerCore.Tests.Blocking;
using DnsServerCore.Tests.EndToEnd;
using TechnitiumLibrary.Net.Dns;
using TechnitiumLibrary.Net.Dns.EDnsOptions;
using TechnitiumLibrary.Net.Dns.ResourceRecords;
using Xunit;

namespace DnsServerCore.Tests.Zones;

/// <summary>
/// Signing a primary zone, the proofs of non-existence, and key changes, checked by a validating client on
/// loopback whose only trust anchor is the DS of the zone's own KSK. Every test uses its own zone.
/// </summary>
/// <remarks>
/// Key state changes after signing come from a timer that first fires 30 seconds after signing and then every
/// 15 minutes. Tests that need it build a zone whose TTLs and SOA timers are all zero, so every state change is
/// due at once, and run the timer's callback themselves.
/// </remarks>
public sealed class DnssecSigningTests : IClassFixture<DnssecSigningTests.Running>
{
    private const string Host = "host.";

    private static readonly TimeSpan TimerPass = TimeSpan.FromSeconds(60);

    private readonly LoopbackServer _harness;

    public DnssecSigningTests(Running running)
    {
        _harness = running.Harness;
    }

    private AuthZoneManager Zones => _harness.Server.AuthZoneManager;

    [Theory]
    [InlineData(DnssecAlgorithm.ECDSAP256SHA256, -1, false)]
    [InlineData(DnssecAlgorithm.ECDSAP256SHA256, -1, true)]
    [InlineData(DnssecAlgorithm.RSASHA256, 2048, false)]
    [InlineData(DnssecAlgorithm.RSASHA256, 2048, true)]
    public async Task SignedZone_AnswersAndDenialsValidateFromTheKskDs(
        DnssecAlgorithm algorithm,
        int keySize,
        bool nsec3
    )
    {
        string zone = "signed-" + algorithm.ToString().ToLowerInvariant() + (nsec3 ? "-nsec3" : "-nsec") + ".test";
        AuthZoneInfo info = CreateZone(zone);
        Zones.SignPrimaryZone(zone, Key(algorithm, DnssecPrivateKeyType.KeySigningKey, keySize),
            Key(algorithm, DnssecPrivateKeyType.ZoneSigningKey, keySize), 3600, nsec3);

        Assert.Equal(nsec3 ? AuthZoneDnssecStatus.SignedWithNSEC3 : AuthZoneDnssecStatus.SignedWithNSEC, Status(info));
        DnssecPrivateKey ksk = Assert.Single(info.DnssecPrivateKeys, IsKsk);
        DnssecPrivateKey zsk = Assert.Single(info.DnssecPrivateKeys, static key => !IsKsk(key));
        Assert.Equal(DnssecPrivateKeyState.Published, ksk.State);
        Assert.Equal(DnssecPrivateKeyState.Active, zsk.State);

        IReadOnlyList<DnsResourceRecord> dnsKeys = Zones.GetRecords(zone, zone, DnsResourceRecordType.DNSKEY);
        Assert.Equal(2, dnsKeys.Count);
        Assert.Contains(dnsKeys, record => KeyOf(record).ComputedKeyTag == ksk.KeyTag
            && KeyOf(record).Flags == (DnsDnsKeyFlag.ZoneKey | DnsDnsKeyFlag.SecureEntryPoint));
        Assert.Contains(dnsKeys, record => KeyOf(record).ComputedKeyTag == zsk.KeyTag
            && KeyOf(record).Flags == DnsDnsKeyFlag.ZoneKey);
        Assert.Equal(nsec3 ? 1 : 0, Zones.GetRecords(zone, zone, DnsResourceRecordType.NSEC3PARAM).Count);
        Assert.Equal(nsec3 ? 0 : 1, Zones.GetRecords(zone, zone, DnsResourceRecordType.NSEC).Count);

        DnsDatagram raw = await QueryWithDnssecOkAsync(Host + zone, DnsResourceRecordType.A);
        Assert.Contains(raw.Answer, static record => record.Type == DnsResourceRecordType.A);
        DnsResourceRecord rrsig = Assert.Single(
            raw.Answer,
            static record => record.Type == DnsResourceRecordType.RRSIG
        );
        Assert.Equal(DnsResourceRecordType.A, SigOf(rrsig).TypeCovered);
        Assert.Equal(zsk.KeyTag, SigOf(rrsig).KeyTag);
        Assert.Equal(algorithm, SigOf(rrsig).Algorithm);

        await AssertValidatedAsync(zone);
    }

    [Fact]
    public async Task RecordChangedAfterSigning_IsSignedAndItsDeletionIsProved()
    {
        const string zone = "after-signing.test";
        CreateZone(zone);
        SignWithEcdsa(zone, nsec3: false);
        uint serial = RecordEditTests.SerialOf(_harness.Server, zone);

        Zones.AddRecord(zone, Address("later." + zone, "192.0.2.20"));
        Assert.True(RecordEditTests.SerialOf(_harness.Server, zone) > serial);

        DnsDatagram added = await ValidatingClient(zone).ResolveAsync("later." + zone, DnsResourceRecordType.A,
            TestContext.Current.CancellationToken);
        Assert.Contains(added.Answer, static record => record.Type == DnsResourceRecordType.RRSIG);
        Assert.Equal(IPAddress.Parse("192.0.2.20"), ResolutionTests.AddressOf(Assert.Single(added.Answer,
            static record => record.Type == DnsResourceRecordType.A)));

        Zones.DeleteRecords(zone, "later." + zone, DnsResourceRecordType.A);
        DnsDatagram deleted = await ValidatingClient(zone).ResolveAsync("later." + zone, DnsResourceRecordType.A,
            TestContext.Current.CancellationToken);
        Assert.Equal(DnsResponseCode.NxDomain, deleted.RCODE);
    }

    [Fact]
    public async Task ConvertBetweenNsecAndNsec3_SwapsTheDenialRecordsAndKeepsThemValid()
    {
        const string zone = "convert-proofs.test";
        AuthZoneInfo info = CreateZone(zone);
        SignWithEcdsa(zone, nsec3: false);
        uint serial = RecordEditTests.SerialOf(_harness.Server, zone);

        Zones.ConvertPrimaryZoneToNSEC3(zone, 0, 0);

        Assert.Equal(AuthZoneDnssecStatus.SignedWithNSEC3, Status(info));
        Assert.DoesNotContain(AllRecords(zone), static record => record.Type == DnsResourceRecordType.NSEC);
        Assert.Contains(AllRecords(zone), static record => record.Type == DnsResourceRecordType.NSEC3);
        Assert.True(RecordEditTests.SerialOf(_harness.Server, zone) > serial);
        await AssertValidatedAsync(zone);

        Zones.ConvertPrimaryZoneToNSEC(zone);

        Assert.Equal(AuthZoneDnssecStatus.SignedWithNSEC, Status(info));
        Assert.DoesNotContain(AllRecords(zone), static record => record.Type is DnsResourceRecordType.NSEC3
            or DnsResourceRecordType.NSEC3PARAM);
        Assert.Contains(AllRecords(zone), static record => record.Type == DnsResourceRecordType.NSEC);
        await AssertValidatedAsync(zone);
    }

    [Fact]
    public async Task UpdateNsec3Parameters_RebuildsTheChainWithTheNewIterationsAndSalt()
    {
        const string zone = "nsec3-params.test";
        CreateZone(zone);
        SignWithEcdsa(zone, nsec3: true);

        Zones.UpdatePrimaryZoneNSEC3Parameters(zone, 5, 8);

        DnsNSEC3PARAMRecordData param = (DnsNSEC3PARAMRecordData)Assert.Single(
            Zones.GetRecords(zone, zone, DnsResourceRecordType.NSEC3PARAM)
        ).RDATA;
        Assert.Equal(5, param.Iterations);
        Assert.Equal(8, param.Salt.Length);

        List<DnsNSEC3RecordData> chain = AllRecords(zone)
            .Where(static record => record.Type == DnsResourceRecordType.NSEC3)
            .Select(static record => (DnsNSEC3RecordData)record.RDATA)
            .ToList();
        Assert.NotEmpty(chain);
        Assert.All(chain, nsec3 =>
        {
            Assert.Equal(5, nsec3.Iterations);
            Assert.Equal(param.Salt, nsec3.Salt);
        });
        await AssertValidatedAsync(zone);
    }

    [Fact]
    public void DnssecOperationsInTheWrongState_AreRefused()
    {
        const string zone = "wrong-state.test";
        CreateZone(zone);

        Assert.Throws<DnsServerException>(() => Zones.UnsignPrimaryZone(zone));
        Assert.Throws<DnsServerException>(() => Zones.ConvertPrimaryZoneToNSEC(zone));

        SignWithEcdsa(zone, nsec3: false);

        Assert.Throws<DnsServerException>(() => SignWithEcdsa(zone, nsec3: true));
        Assert.Throws<DnsServerException>(() => Zones.ConvertPrimaryZoneToNSEC(zone));
        Assert.Throws<DnsServerException>(() => Zones.UpdatePrimaryZoneNSEC3Parameters(zone, 1, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => Zones.ConvertPrimaryZoneToNSEC3(zone, 51, 0));
    }

    [Theory]
    [InlineData("unsign-nsec.test", false)]
    [InlineData("unsign-nsec3.test", true)]
    public async Task Unsign_RemovesEveryDnssecRecordAndTheKeys(string zone, bool nsec3)
    {
        AuthZoneInfo info = CreateZone(zone);
        int unsignedCount = AllRecords(zone).Count;
        SignWithEcdsa(zone, nsec3);

        Zones.UnsignPrimaryZone(zone);

        Assert.Equal(AuthZoneDnssecStatus.Unsigned, Status(info));
        Assert.True(info.DnssecPrivateKeys is null || info.DnssecPrivateKeys.Count == 0);
        Assert.DoesNotContain(AllRecords(zone), static record => record.Type is DnsResourceRecordType.DNSKEY
            or DnsResourceRecordType.RRSIG or DnsResourceRecordType.NSEC or DnsResourceRecordType.NSEC3
            or DnsResourceRecordType.NSEC3PARAM);
        Assert.Equal(unsignedCount, AllRecords(zone).Count);

        DnsDatagram raw = await QueryWithDnssecOkAsync(Host + zone, DnsResourceRecordType.A);
        Assert.Single(raw.Answer);
        Assert.Equal(DnsResourceRecordType.A, raw.Answer[0].Type);
    }

    [Fact]
    public void GeneratedKey_IsPublishedOnlyOnRequest_AndOnlyAnUnpublishedKeyCanBeDeleted()
    {
        const string zone = "generated-key.test";
        AuthZoneInfo info = CreateZone(zone);
        SignWithEcdsa(zone, nsec3: false);

        DnssecPrivateKey first = Zones.GenerateAndAddPrimaryZoneDnssecPrivateKey(
            zone,
            DnssecPrivateKeyType.ZoneSigningKey,
            DnssecAlgorithm.ECDSAP256SHA256,
            30
        );
        Assert.Equal(DnssecPrivateKeyState.Generated, first.State);
        Assert.Equal(2, Zones.GetRecords(zone, zone, DnsResourceRecordType.DNSKEY).Count);

        Zones.DeletePrimaryZoneDnssecPrivateKey(zone, first.KeyTag);
        Assert.DoesNotContain(info.DnssecPrivateKeys, key => key.KeyTag == first.KeyTag);

        DnssecPrivateKey second = Zones.GenerateAndAddPrimaryZoneDnssecPrivateKey(
            zone,
            DnssecPrivateKeyType.ZoneSigningKey,
            DnssecAlgorithm.ECDSAP256SHA256,
            30
        );
        Zones.PublishAllGeneratedPrimaryZoneDnssecPrivateKeys(zone);

        Assert.Equal(DnssecPrivateKeyState.Published, second.State);
        Assert.Contains(
            Zones.GetRecords(zone, zone, DnsResourceRecordType.DNSKEY),
            record => KeyOf(record).ComputedKeyTag == second.KeyTag
        );
        Assert.Throws<DnsServerException>(() => Zones.DeletePrimaryZoneDnssecPrivateKey(zone, second.KeyTag));
        Assert.Throws<DnsServerException>(() => Zones.PublishAllGeneratedPrimaryZoneDnssecPrivateKeys(zone));
    }

    /// <summary>
    /// Records current behavior: right after signing the KSK is only Published, so the DNSKEY TTL can't be
    /// changed until the DNSSEC timer has moved the KSK on, which takes at least 30 seconds.
    /// </summary>
    [Fact]
    public void UpdateDnsKeyTtl_RightAfterSigning_IsRefused_RecordsCurrentBehavior()
    {
        const string zone = "dnskey-ttl.test";
        CreateZone(zone);
        SignWithEcdsa(zone, nsec3: false);

        DnsServerException refused = Assert.Throws<DnsServerException>(
            () => Zones.UpdatePrimaryZoneDnsKeyTtl(zone, 600)
        );

        Assert.Contains("other than Ready or Active", refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RetiringTheOnlyActiveZsk_IsRefused()
    {
        const string zone = "retire-only.test";
        AuthZoneInfo info = CreateZone(zone);
        SignWithEcdsa(zone, nsec3: false);
        DnssecPrivateKey zsk = Assert.Single(info.DnssecPrivateKeys, static key => !IsKsk(key));

        DnsServerException refused = await Assert.ThrowsAsync<DnsServerException>(
            () => Zones.RetirePrimaryZoneDnsKeyAsync(zone, zsk.KeyTag)
        );

        Assert.Contains("no successor key", refused.Message, StringComparison.Ordinal);
        Assert.Equal(DnssecPrivateKeyState.Active, zsk.State);
    }

    [Fact]
    public async Task ZskRollover_ActivatesTheSuccessor_ThenRetiresAndRemovesTheOldKey()
    {
        const string zone = "zsk-rollover.test";
        AuthZoneInfo info = CreateZeroTtlZone(zone);
        SignWithEcdsa(zone, nsec3: false, dnsKeyTtl: 0);
        DnssecPrivateKey oldZsk = Assert.Single(info.DnssecPrivateKeys, static key => !IsKsk(key));

        Zones.RolloverPrimaryZoneDnsKey(zone, oldZsk.KeyTag);

        DnssecPrivateKey newZsk = Assert.Single(
            info.DnssecPrivateKeys,
            key => !IsKsk(key) && key.KeyTag != oldZsk.KeyTag
        );
        Assert.True(oldZsk.IsRetiring);
        Assert.Equal(DnssecPrivateKeyState.Published, newZsk.State);
        Assert.Equal(3, Zones.GetRecords(zone, zone, DnsResourceRecordType.DNSKEY).Count);

        RunDnssecTimer(info);
        await DnsRequest.WaitUntilAsync(
            () => oldZsk.State == DnssecPrivateKeyState.Retired
                && SignatureKeyTags(zone).All(tag => tag != oldZsk.KeyTag),
            "the old ZSK to retire and its signatures to go",
            TimerPass
        );
        Assert.Equal(DnssecPrivateKeyState.Active, newZsk.State);
        Assert.Contains(newZsk.KeyTag, SignatureKeyTags(zone));

        RunDnssecTimer(info);
        await DnsRequest.WaitUntilAsync(
            () => info.DnssecPrivateKeys.All(key => key.KeyTag != oldZsk.KeyTag),
            "the old ZSK to be unpublished",
            TimerPass
        );
        Assert.DoesNotContain(
            Zones.GetRecords(zone, zone, DnsResourceRecordType.DNSKEY),
            record => KeyOf(record).ComputedKeyTag == oldZsk.KeyTag
        );
        await AssertValidatedAsync(zone);
    }

    /// <summary>
    /// The timer makes a published KSK Ready, then activates it only once the parent serves a matching DS
    /// that validates from the root, which a test can't arrange. So each KSK is activated by hand here.
    /// </summary>
    [Fact]
    public async Task KskRollover_ReachesRetiredOnceTheSuccessorIsActivatedByHand()
    {
        const string zone = "ksk-rollover.test";
        AuthZoneInfo info = CreateZeroTtlZone(zone);
        SignWithEcdsa(zone, nsec3: false, dnsKeyTtl: 0);
        DnssecPrivateKey oldKsk = Assert.Single(info.DnssecPrivateKeys, IsKsk);

        RunDnssecTimer(info);
        await DnsRequest.WaitUntilAsync(
            () => oldKsk.State == DnssecPrivateKeyState.Ready,
            "the first KSK to become Ready",
            TimerPass
        );
        Zones.ActivatePrimaryZoneKskDnsKey(zone, oldKsk.KeyTag);
        Assert.Equal(DnssecPrivateKeyState.Active, oldKsk.State);

        Zones.RolloverPrimaryZoneDnsKey(zone, oldKsk.KeyTag);
        DnssecPrivateKey newKsk = Assert.Single(
            info.DnssecPrivateKeys,
            key => IsKsk(key) && key.KeyTag != oldKsk.KeyTag
        );
        Assert.True(oldKsk.IsRetiring);
        Assert.Equal(DnssecPrivateKeyState.Published, newKsk.State);

        RunDnssecTimer(info);
        await DnsRequest.WaitUntilAsync(
            () => newKsk.State == DnssecPrivateKeyState.Ready,
            "the new KSK to become Ready",
            TimerPass
        );
        Assert.Equal(DnssecPrivateKeyState.Active, oldKsk.State);

        Zones.ActivatePrimaryZoneKskDnsKey(zone, newKsk.KeyTag);
        RunDnssecTimer(info);
        await DnsRequest.WaitUntilAsync(
            () => oldKsk.State == DnssecPrivateKeyState.Retired,
            "the old KSK to retire",
            TimerPass
        );

        // A retired KSK stays published until the parent's DS TTL has passed, a day when the parent can't be
        // asked, so it still signs the DNSKEY set.
        Assert.Contains(
            Zones.GetRecords(zone, zone, DnsResourceRecordType.DNSKEY),
            record => KeyOf(record).ComputedKeyTag == oldKsk.KeyTag
        );
        Assert.True(oldKsk.StateTransitionBy > DateTime.UtcNow.AddHours(1));
    }

    private static bool IsKsk(DnssecPrivateKey key) => key.KeyType == DnssecPrivateKeyType.KeySigningKey;

    private static DnsDNSKEYRecordData KeyOf(DnsResourceRecord record) => (DnsDNSKEYRecordData)record.RDATA;

    private static DnsRRSIGRecordData SigOf(DnsResourceRecord record) => (DnsRRSIGRecordData)record.RDATA;

    private static AuthZoneDnssecStatus Status(AuthZoneInfo info) => info.ApexZone.DnssecStatus;

    private static DnssecPrivateKey Key(DnssecAlgorithm algorithm, DnssecPrivateKeyType type, int keySize = -1)
    {
        DnssecPrivateKey key = DnssecPrivateKey.Create(algorithm, type, keySize);
        if (type == DnssecPrivateKeyType.ZoneSigningKey)
            key.RolloverDays = 30;

        return key;
    }

    private static DnsResourceRecord Address(string name, string address, uint ttl = 300) =>
        new(name, DnsResourceRecordType.A, DnsClass.IN, ttl, new DnsARecordData(IPAddress.Parse(address)));

    /// <summary>
    /// Runs the DNSSEC timer's callback now. It is private and async void, so it is reached by reflection and
    /// callers poll for the state it should reach.
    /// </summary>
    internal static void RunDnssecTimer(AuthZoneInfo info)
    {
        MethodInfo callback = info.ApexZone.GetType().GetMethod(
            "DnssecTimerCallback",
            BindingFlags.NonPublic | BindingFlags.Instance
        ) ?? throw new InvalidOperationException("PrimaryZone no longer has DnssecTimerCallback.");

        callback.Invoke(info.ApexZone, [null]);
    }

    private AuthZoneInfo CreateZone(string zone)
    {
        AuthZoneInfo info = Zones.CreatePrimaryZone(zone, false)
            ?? throw new InvalidOperationException("Zone exists: " + zone);
        info.Notify = AuthZoneNotify.None;
        Zones.SetRecord(zone, Address(Host + zone, "192.0.2.1"));
        return info;
    }

    /// <summary>
    /// A zone whose record TTLs and SOA refresh and retry are zero, so key state changes are due at once.
    /// </summary>
    private AuthZoneInfo CreateZeroTtlZone(string zone)
    {
        AuthZoneInfo info = CreateZone(zone);
        DnsSOARecordData soa = (DnsSOARecordData)Zones.GetRecords(zone, zone, DnsResourceRecordType.SOA)[0].RDATA;
        DnsNSRecordData ns = (DnsNSRecordData)Zones.GetRecords(zone, zone, DnsResourceRecordType.NS)[0].RDATA;

        Zones.SetRecord(zone, new DnsResourceRecord(zone, DnsResourceRecordType.SOA, DnsClass.IN, 0,
            new DnsSOARecordData(soa.PrimaryNameServer, soa.ResponsiblePerson, soa.Serial, 0, 0, soa.Expire, 0)));
        Zones.SetRecord(zone, new DnsResourceRecord(zone, DnsResourceRecordType.NS, DnsClass.IN, 0, ns));
        Zones.SetRecord(zone, Address(Host + zone, "192.0.2.1", ttl: 0));
        return info;
    }

    private void SignWithEcdsa(string zone, bool nsec3, uint dnsKeyTtl = 3600) =>
        Zones.SignPrimaryZone(
            zone,
            Key(DnssecAlgorithm.ECDSAP256SHA256, DnssecPrivateKeyType.KeySigningKey),
            Key(DnssecAlgorithm.ECDSAP256SHA256, DnssecPrivateKeyType.ZoneSigningKey),
            dnsKeyTtl,
            nsec3
        );

    private List<DnsResourceRecord> AllRecords(string zone)
    {
        List<DnsResourceRecord> records = [];
        Zones.ListAllZoneRecords(zone, records);
        return records;
    }

    /// <summary>The key tags of the RRSIGs over everything but the DNSKEY set, which only KSKs sign.</summary>
    private HashSet<ushort> SignatureKeyTags(string zone) =>
        AllRecords(zone)
            .Where(static record => record.Type == DnsResourceRecordType.RRSIG)
            .Select(SigOf)
            .Where(static sig => sig.TypeCovered != DnsResourceRecordType.DNSKEY)
            .Select(static sig => sig.KeyTag)
            .ToHashSet();

    private DnsClient ValidatingClient(string zone)
    {
        DnsClient client = new(new NameServerAddress(_harness.EndPoints[0], DnsTransportProtocol.Udp))
        {
            DnssecValidation = true,
            Timeout = 10000,
            Retries = 1,
        };
        Zones.LoadTrustAnchorsTo(client, zone, DnsResourceRecordType.A);
        return client;
    }

    /// <summary>
    /// A name, a missing name, and a missing type at a name all validate. The client throws when an answer's
    /// signatures or a denial's NSEC or NSEC3 proof fail.
    /// </summary>
    private async Task AssertValidatedAsync(string zone)
    {
        DnsClient client = ValidatingClient(zone);

        DnsDatagram found = await client.ResolveAsync(Host + zone, DnsResourceRecordType.A,
            TestContext.Current.CancellationToken);
        DnsDatagram missingName = await client.ResolveAsync("missing." + zone, DnsResourceRecordType.A,
            TestContext.Current.CancellationToken);
        DnsDatagram missingType = await client.ResolveAsync(Host + zone, DnsResourceRecordType.AAAA,
            TestContext.Current.CancellationToken);

        Assert.Equal(IPAddress.Parse("192.0.2.1"), ResolutionTests.AddressOf(Assert.Single(found.Answer,
            static record => record.Type == DnsResourceRecordType.A)));
        Assert.Equal(DnsResponseCode.NxDomain, missingName.RCODE);
        Assert.Equal(DnsResponseCode.NoError, missingType.RCODE);
        Assert.DoesNotContain(missingType.Answer, static record => record.Type == DnsResourceRecordType.AAAA);
    }

    private Task<DnsDatagram> QueryWithDnssecOkAsync(string name, DnsResourceRecordType type)
    {
        DnsDatagram request = new(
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
            [new DnsQuestionRecord(name, type, DnsClass.IN)],
            null,
            null,
            null,
            1232,
            EDnsHeaderFlags.DNSSEC_OK
        );

        return _harness.ClientFor(DnsTransportProtocol.Tcp)
            .RawResolveAsync(request, TestContext.Current.CancellationToken);
    }

    public sealed class Running : IAsyncLifetime
    {
        private LoopbackServer? _harness;

        internal LoopbackServer Harness => _harness ?? throw new InvalidOperationException("Not initialized.");

        public async ValueTask InitializeAsync()
        {
            _harness = await LoopbackServer.StartAsync();
        }

        public async ValueTask DisposeAsync()
        {
            if (_harness is not null)
                await _harness.DisposeAsync();
        }
    }
}
