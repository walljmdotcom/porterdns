using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using DnsServerCore.Dns;
using DnsServerCore.Dns.Dnssec;
using DnsServerCore.Dns.ResourceRecords;
using DnsServerCore.Dns.ZoneManagers;
using DnsServerCore.Dns.Zones;
using DnsServerCore.Tests.Config;
using TechnitiumLibrary.Net;
using TechnitiumLibrary.Net.Dns;
using TechnitiumLibrary.Net.Dns.ResourceRecords;
using Xunit;

namespace DnsServerCore.Tests.Zones;

/// <summary>
/// Converting a zone between primary and conditional forwarder, and cloning a zone, through the zone manager of a
/// server that isn't listening.
/// </summary>
public sealed class ZoneConvertAndCloneTests
{
    [Fact]
    public async Task PrimaryToForwarder_KeepsRecordsButDropsSoaAndNs()
    {
        await using Server server = Server.Create();
        AuthZoneManager zones = server.Zones;
        zones.CreatePrimaryZone("convert.test", false);
        zones.SetRecord("convert.test", Address("host.convert.test", "192.0.2.1"));
        zones.SetRecord("convert.test", Txt("convert.test", "apex"));

        AuthZoneInfo converted = zones.ConvertZoneTypeTo("convert.test", AuthZoneType.Forwarder);

        Assert.Equal(AuthZoneType.Forwarder, converted.Type);
        Assert.Equal(AuthZoneType.Forwarder, zones.GetAuthZoneInfo("convert.test")?.Type);
        Assert.Single(zones.GetRecords("convert.test", "host.convert.test", DnsResourceRecordType.A));
        Assert.Single(zones.GetRecords("convert.test", "convert.test", DnsResourceRecordType.TXT));
        Assert.Empty(zones.GetRecords("convert.test", "convert.test", DnsResourceRecordType.NS));
        Assert.Empty(zones.GetRecords("convert.test", "convert.test", DnsResourceRecordType.FWD));

        // A forwarder zone gets a placeholder SOA of its own.
        DnsSOARecordData soa = (DnsSOARecordData)Assert.Single(
            zones.GetRecords("convert.test", "convert.test", DnsResourceRecordType.SOA)
        ).RDATA;
        Assert.Equal("invalid", soa.ResponsiblePerson);
    }

    /// <summary>
    /// Records current behavior: the forwarder zone's placeholder SOA is carried over and replaces the one the
    /// new primary zone made, so the primary's SOA names "invalid" as its responsible person and has a TTL of 0.
    /// </summary>
    [Fact]
    public async Task ForwarderToPrimary_KeepsRecordsAndThePlaceholderSoa_RecordsCurrentBehavior()
    {
        await using Server server = Server.Create();
        AuthZoneManager zones = server.Zones;
        zones.CreateForwarderZone("fwd-convert.test", DnsTransportProtocol.Udp, "192.0.2.53", false,
            DnsForwarderRecordProxyType.DefaultProxy, null, 0, null, null, null);
        zones.SetRecord("fwd-convert.test", Address("host.fwd-convert.test", "192.0.2.1"));

        AuthZoneInfo converted = zones.ConvertZoneTypeTo("fwd-convert.test", AuthZoneType.Primary);

        Assert.Equal(AuthZoneType.Primary, converted.Type);
        Assert.Single(zones.GetRecords("fwd-convert.test", "host.fwd-convert.test", DnsResourceRecordType.A));
        Assert.Empty(zones.GetRecords("fwd-convert.test", "fwd-convert.test", DnsResourceRecordType.FWD));
        Assert.Single(zones.GetRecords("fwd-convert.test", "fwd-convert.test", DnsResourceRecordType.NS));
        DnsResourceRecord soa = Assert.Single(
            zones.GetRecords("fwd-convert.test", "fwd-convert.test", DnsResourceRecordType.SOA)
        );
        Assert.Equal("invalid", ((DnsSOARecordData)soa.RDATA).ResponsiblePerson);
        Assert.Equal(0u, soa.OriginalTtlValue);
    }

    /// <summary>
    /// Records current behavior: converting makes a fresh zone, so the zone's options go back to their defaults,
    /// including a disabled zone coming back enabled.
    /// </summary>
    [Fact]
    public async Task Convert_ResetsZoneOptions_RecordsCurrentBehavior()
    {
        await using Server server = Server.Create();
        AuthZoneManager zones = server.Zones;
        AuthZoneInfo source = zones.CreatePrimaryZone("convert-options.test", false)
            ?? throw new InvalidOperationException("Zone exists.");
        source.Disabled = true;
        source.QueryAccess = AuthZoneQueryAccess.Deny;

        AuthZoneInfo converted = zones.ConvertZoneTypeTo("convert-options.test", AuthZoneType.Forwarder);

        Assert.False(converted.Disabled);
        Assert.Equal(AuthZoneQueryAccess.Allow, converted.QueryAccess);
    }

    [Theory]
    [InlineData(AuthZoneType.Primary)]
    [InlineData(AuthZoneType.Secondary)]
    [InlineData(AuthZoneType.Stub)]
    public async Task PrimaryToAnythingButForwarder_IsRefusedAndTheZoneStays(AuthZoneType target)
    {
        await using Server server = Server.Create();
        AuthZoneManager zones = server.Zones;
        zones.CreatePrimaryZone("convert-refused.test", false);
        zones.SetRecord("convert-refused.test", Address("host.convert-refused.test", "192.0.2.1"));

        Assert.Throws<DnsServerException>(() => zones.ConvertZoneTypeTo("convert-refused.test", target));

        AuthZoneInfo? info = zones.GetAuthZoneInfo("convert-refused.test");
        Assert.NotNull(info);
        Assert.Equal(AuthZoneType.Primary, info.Type);
        Assert.Single(zones.GetRecords("convert-refused.test", "host.convert-refused.test", DnsResourceRecordType.A));
    }

    [Fact]
    public async Task SignedPrimaryToForwarder_IsRefusedSoTheKeysAreNotLost()
    {
        await using Server server = Server.Create();
        AuthZoneManager zones = server.Zones;
        zones.CreatePrimaryZone("convert-signed.test", false);
        SignWithEcdsa(zones, "convert-signed.test");

        DnsServerException refused = Assert.Throws<DnsServerException>(
            () => zones.ConvertZoneTypeTo("convert-signed.test", AuthZoneType.Forwarder)
        );

        Assert.Contains("DNSSEC private keys", refused.Message, StringComparison.Ordinal);
        Assert.Equal(AuthZoneType.Primary, zones.GetAuthZoneInfo("convert-signed.test")?.Type);
    }

    [Fact]
    public async Task ClonePrimary_RenamesRecordsAndKeepsCommentsDisabledFlagsAndTransferOptions()
    {
        await using Server server = Server.Create();
        AuthZoneManager zones = server.Zones;
        AuthZoneInfo source = zones.CreatePrimaryZone("source.test", false)
            ?? throw new InvalidOperationException("Zone exists.");
        source.ZoneTransfer = AuthZoneTransfer.UseSpecifiedNetworkACL;
        source.ZoneTransferNetworkACL = [NetworkAccessControl.Parse("192.0.2.0/24")];
        source.ZoneTransferTsigKeyNames = new HashSet<string> { "xfr-key" };
        source.Notify = AuthZoneNotify.SpecifiedNameServers;
        source.NotifyNameServers = [IPAddress.Parse("192.0.2.53")];
        source.Update = AuthZoneUpdate.UseSpecifiedNetworkACL;
        source.UpdateNetworkACL = [NetworkAccessControl.Parse("192.0.2.0/24")];
        source.UpdateSecurityPolicies =
            new Dictionary<string, IReadOnlyDictionary<string, IReadOnlyList<DnsResourceRecordType>>>
        {
            ["update-key"] = new Dictionary<string, IReadOnlyList<DnsResourceRecordType>>
            {
                ["*.source.test"] = [DnsResourceRecordType.A],
            },
        };

        DnsResourceRecord commented = Address("host.source.test", "192.0.2.1");
        commented.GetAuthGenericRecordInfo().Comments = "the printer";
        zones.SetRecord("source.test", commented);
        DnsResourceRecord disabled = Address("off.source.test", "192.0.2.2");
        disabled.GetAuthGenericRecordInfo().Disabled = true;
        zones.SetRecord("source.test", disabled);

        AuthZoneInfo clone = zones.CloneZone("clone.test", "source.test");

        Assert.Equal(AuthZoneType.Primary, clone.Type);
        DnsResourceRecord host = Assert.Single(
            zones.GetRecords("clone.test", "host.clone.test", DnsResourceRecordType.A)
        );
        Assert.Equal("the printer", host.GetAuthGenericRecordInfo().Comments);
        DnsResourceRecord off = Assert.Single(
            zones.GetRecords("clone.test", "off.clone.test", DnsResourceRecordType.A)
        );
        Assert.True(off.GetAuthGenericRecordInfo().Disabled);

        Assert.Equal(AuthZoneTransfer.UseSpecifiedNetworkACL, clone.ZoneTransfer);
        Assert.Equal(source.ZoneTransferNetworkACL, clone.ZoneTransferNetworkACL);
        Assert.Equal(["xfr-key"], clone.ZoneTransferTsigKeyNames);
        Assert.Equal(AuthZoneNotify.SpecifiedNameServers, clone.Notify);
        Assert.Equal([IPAddress.Parse("192.0.2.53")], clone.NotifyNameServers);
        Assert.Equal(AuthZoneUpdate.UseSpecifiedNetworkACL, clone.Update);
        Assert.Equal(source.UpdateNetworkACL, clone.UpdateNetworkACL);
        Assert.NotNull(clone.UpdateSecurityPolicies);
        Assert.Equal(["*.clone.test"], clone.UpdateSecurityPolicies["update-key"].Keys);

        // The source keeps its own records.
        Assert.Single(zones.GetRecords("source.test", "host.source.test", DnsResourceRecordType.A));
    }

    /// <summary>
    /// Records current behavior: a clone copies the source's SOA as it is, so the responsible person still names
    /// the source zone, and query access is not among the options it copies.
    /// </summary>
    [Fact]
    public async Task ClonePrimary_KeepsTheSourceSoaAndDropsQueryAccess_RecordsCurrentBehavior()
    {
        await using Server server = Server.Create();
        AuthZoneManager zones = server.Zones;
        AuthZoneInfo source = zones.CreatePrimaryZone("soa-source.test", false)
            ?? throw new InvalidOperationException("Zone exists.");
        source.QueryAccess = AuthZoneQueryAccess.Deny;

        AuthZoneInfo clone = zones.CloneZone("soa-clone.test", "soa-source.test");

        DnsSOARecordData soa = (DnsSOARecordData)Assert.Single(
            zones.GetRecords("soa-clone.test", "soa-clone.test", DnsResourceRecordType.SOA)
        ).RDATA;
        Assert.Equal("hostadmin@soa-source.test", soa.ResponsiblePerson);
        Assert.Equal(AuthZoneQueryAccess.Allow, clone.QueryAccess);
    }

    [Fact]
    public async Task CloneSignedPrimary_LeavesOutTheDnssecRecordsAndIsUnsigned()
    {
        await using Server server = Server.Create();
        AuthZoneManager zones = server.Zones;
        zones.CreatePrimaryZone("signed-source.test", false);
        zones.SetRecord("signed-source.test", Address("host.signed-source.test", "192.0.2.1"));
        SignWithEcdsa(zones, "signed-source.test");

        AuthZoneInfo clone = zones.CloneZone("signed-clone.test", "signed-source.test");

        Assert.Equal(AuthZoneDnssecStatus.Unsigned, clone.ApexZone.DnssecStatus);
        List<DnsResourceRecord> records = [];
        zones.ListAllZoneRecords("signed-clone.test", records);
        Assert.DoesNotContain(records, static record => record.Type is DnsResourceRecordType.DNSKEY
            or DnsResourceRecordType.RRSIG or DnsResourceRecordType.NSEC);
        Assert.Single(zones.GetRecords("signed-clone.test", "host.signed-clone.test", DnsResourceRecordType.A));
    }

    [Fact]
    public async Task CloneForwarder_KeepsTheFwdRecords()
    {
        await using Server server = Server.Create();
        AuthZoneManager zones = server.Zones;
        zones.CreateForwarderZone("fwd-source.test", DnsTransportProtocol.Tcp, "192.0.2.53", false,
            DnsForwarderRecordProxyType.DefaultProxy, null, 0, null, null, null);

        AuthZoneInfo clone = zones.CloneZone("fwd-clone.test", "fwd-source.test");

        Assert.Equal(AuthZoneType.Forwarder, clone.Type);
        DnsForwarderRecordData fwd = (DnsForwarderRecordData)Assert.Single(
            zones.GetRecords("fwd-clone.test", "fwd-clone.test", DnsResourceRecordType.FWD)
        ).RDATA;
        Assert.Equal("192.0.2.53", fwd.Forwarder);
        Assert.Equal(DnsTransportProtocol.Tcp, fwd.Protocol);
    }

    [Fact]
    public async Task CloneOntoAnExistingZoneOrFromAMissingOne_IsRefused()
    {
        await using Server server = Server.Create();
        AuthZoneManager zones = server.Zones;
        zones.CreatePrimaryZone("taken-source.test", false);
        zones.CreatePrimaryZone("taken.test", false);

        Assert.Throws<DnsServerException>(() => zones.CloneZone("taken.test", "taken-source.test"));
        Assert.Throws<DnsServerException>(() => zones.CloneZone("new.test", "absent.test"));
    }

    internal static DnsResourceRecord Address(string name, string address) =>
        new(name, DnsResourceRecordType.A, DnsClass.IN, 300, new DnsARecordData(IPAddress.Parse(address)));

    private static DnsResourceRecord Txt(string name, string text) =>
        new(name, DnsResourceRecordType.TXT, DnsClass.IN, 300, new DnsTXTRecordData(text));

    private static void SignWithEcdsa(AuthZoneManager zones, string zone) =>
        zones.SignPrimaryZone(
            zone,
            DnssecPrivateKey.Create(DnssecAlgorithm.ECDSAP256SHA256, DnssecPrivateKeyType.KeySigningKey),
            DnssecPrivateKey.Create(DnssecAlgorithm.ECDSAP256SHA256, DnssecPrivateKeyType.ZoneSigningKey),
            3600,
            false
        );

    /// <summary>A server that isn't listening, with its own config folder and log.</summary>
    private sealed class Server : IAsyncDisposable
    {
        private readonly ConfigFolder _folder;
        private readonly LogManager _log;
        private readonly DnsServer _server;

        private Server(ConfigFolder folder, LogManager log, DnsServer server)
        {
            _folder = folder;
            _log = log;
            _server = server;
        }

        public AuthZoneManager Zones => _server.AuthZoneManager;

        public static Server Create()
        {
            ConfigFolder folder = new();
            LogManager log = new(false, folder.Path);
            return new Server(folder, log, ServerConfigCompatibilityTests.NewServer(folder, log));
        }

        public async ValueTask DisposeAsync()
        {
            await _server.DisposeAsync();
            await _log.DisposeAsync();
            _folder.Dispose();
        }
    }
}
