using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Mail;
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
    /// The forwarder zone's placeholder SOA (responsible person "invalid", TTL 0) stays behind: the primary gets the
    /// SOA a new primary zone gets, naming this server and the default responsible person, with the default TTLs.
    /// </summary>
    [Theory]
    [InlineData(null, "hostadmin@fwd-convert.test")]
    [InlineData("dns@home.test", "dns@home.test")]
    public async Task ForwarderToPrimary_KeepsRecordsAndWritesARealSoa(string? defaultPerson, string expectedPerson)
    {
        await using Server server = Server.Create();
        AuthZoneManager zones = server.Zones;
        server.Dns.DefaultResponsiblePerson = defaultPerson is null ? null : new MailAddress(defaultPerson);
        zones.CreateForwarderZone("fwd-convert.test", DnsTransportProtocol.Udp, "192.0.2.53", false,
            DnsForwarderRecordProxyType.DefaultProxy, null, 0, null, null, null);
        zones.SetRecord("fwd-convert.test", Address("host.fwd-convert.test", "192.0.2.1"));

        AuthZoneInfo converted = zones.ConvertZoneTypeTo("fwd-convert.test", AuthZoneType.Primary);

        Assert.Equal(AuthZoneType.Primary, converted.Type);
        Assert.Single(zones.GetRecords("fwd-convert.test", "host.fwd-convert.test", DnsResourceRecordType.A));
        Assert.Empty(zones.GetRecords("fwd-convert.test", "fwd-convert.test", DnsResourceRecordType.FWD));

        DnsResourceRecord ns = Assert.Single(
            zones.GetRecords("fwd-convert.test", "fwd-convert.test", DnsResourceRecordType.NS)
        );
        Assert.Equal(server.Dns.ServerDomain, ((DnsNSRecordData)ns.RDATA).NameServer);
        Assert.Equal(zones.DefaultNsRecordTtl, ns.OriginalTtlValue);

        DnsResourceRecord soaRecord = Assert.Single(
            zones.GetRecords("fwd-convert.test", "fwd-convert.test", DnsResourceRecordType.SOA)
        );
        DnsSOARecordData soa = (DnsSOARecordData)soaRecord.RDATA;
        Assert.Equal(expectedPerson, soa.ResponsiblePerson);
        Assert.Equal(server.Dns.ServerDomain, soa.PrimaryNameServer);
        Assert.Equal(zones.DefaultSoaRecordTtl, soa.Minimum);
        Assert.Equal(zones.DefaultSoaRecordTtl, soaRecord.OriginalTtlValue);
    }

    /// <summary>
    /// Every direction a zone converts keeps its options. A forwarder has no name servers of its own, so a setting
    /// that names them loses that part and allows no more than it did.
    /// </summary>
    [Theory]
    [InlineData(AuthZoneType.Primary, AuthZoneType.Forwarder)]
    [InlineData(AuthZoneType.Forwarder, AuthZoneType.Primary)]
    public async Task Convert_KeepsZoneOptions(AuthZoneType from, AuthZoneType to)
    {
        await using Server server = Server.Create();
        AuthZoneManager zones = server.Zones;
        AuthZoneInfo source = (from == AuthZoneType.Primary
            ? zones.CreatePrimaryZone("convert-options.test", false)
            : zones.CreateForwarderZone("convert-options.test", DnsTransportProtocol.Udp, "192.0.2.53", false,
                DnsForwarderRecordProxyType.DefaultProxy, null, 0, null, null, null))
            ?? throw new InvalidOperationException("Zone exists.");
        SetOptions(source, "convert-options.test");

        AuthZoneInfo converted = zones.ConvertZoneTypeTo("convert-options.test", to);

        Assert.Equal(to, converted.Type);
        AssertOptions(converted, "convert-options.test");
    }

    [Theory]
    [InlineData(AuthZoneQueryAccess.AllowOnlyZoneNameServers, AuthZoneQueryAccess.Deny)]
    [InlineData(
        AuthZoneQueryAccess.AllowZoneNameServersAndUseSpecifiedNetworkACL,
        AuthZoneQueryAccess.UseSpecifiedNetworkACL
    )]
    [InlineData(AuthZoneQueryAccess.AllowOnlyPrivateNetworks, AuthZoneQueryAccess.AllowOnlyPrivateNetworks)]
    public async Task PrimaryToForwarder_NarrowsSettingsThatNameTheZoneNameServers(
        AuthZoneQueryAccess primaryAccess,
        AuthZoneQueryAccess forwarderAccess
    )
    {
        await using Server server = Server.Create();
        AuthZoneManager zones = server.Zones;
        AuthZoneInfo source = zones.CreatePrimaryZone("convert-narrow.test", false)
            ?? throw new InvalidOperationException("Zone exists.");
        source.QueryAccess = primaryAccess;
        source.ZoneTransfer = AuthZoneTransfer.AllowZoneNameServersAndUseSpecifiedNetworkACL;
        source.Notify = AuthZoneNotify.BothZoneAndSpecifiedNameServers;
        source.Update = AuthZoneUpdate.AllowOnlyZoneNameServers;

        AuthZoneInfo converted = zones.ConvertZoneTypeTo("convert-narrow.test", AuthZoneType.Forwarder);

        Assert.Equal(forwarderAccess, converted.QueryAccess);
        Assert.Equal(AuthZoneTransfer.UseSpecifiedNetworkACL, converted.ZoneTransfer);
        Assert.Equal(AuthZoneNotify.SpecifiedNameServers, converted.Notify);
        Assert.Equal(AuthZoneUpdate.Deny, converted.Update);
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
    /// A clone is a new zone, so its SOA names the responsible person new zones get: the server's default, or
    /// hostadmin at the clone's own name. The rest of the SOA comes from the source.
    /// </summary>
    [Theory]
    [InlineData(null, "hostadmin@soa-clone.test")]
    [InlineData("dns@home.test", "dns@home.test")]
    public async Task ClonePrimary_GetsTheResponsiblePersonANewZoneGets(string? defaultPerson, string expectedPerson)
    {
        await using Server server = Server.Create();
        AuthZoneManager zones = server.Zones;
        AuthZoneInfo source = zones.CreatePrimaryZone("soa-source.test", false)
            ?? throw new InvalidOperationException("Zone exists.");
        DnsSOARecordData edited = new(
            "ns1.soa-source.test",
            "someone@soa-source.test",
            source.ApexZone.GetZoneSoaSerial(),
            7200,
            1800,
            1209600,
            600
        );
        zones.SetRecord(
            "soa-source.test",
            new DnsResourceRecord("soa-source.test", DnsResourceRecordType.SOA, DnsClass.IN, 600, edited)
        );
        server.Dns.DefaultResponsiblePerson = defaultPerson is null ? null : new MailAddress(defaultPerson);

        zones.CloneZone("soa-clone.test", "soa-source.test");

        DnsSOARecordData soa = (DnsSOARecordData)Assert.Single(
            zones.GetRecords("soa-clone.test", "soa-clone.test", DnsResourceRecordType.SOA)
        ).RDATA;
        Assert.Equal(expectedPerson, soa.ResponsiblePerson);
        Assert.Equal("ns1.soa-source.test", soa.PrimaryNameServer);
        Assert.Equal(7200u, soa.Refresh);
        Assert.Equal(1209600u, soa.Expire);
    }

    [Fact]
    public async Task ClonePrimary_CopiesQueryAccess()
    {
        await using Server server = Server.Create();
        AuthZoneManager zones = server.Zones;
        AuthZoneInfo source = zones.CreatePrimaryZone("access-source.test", false)
            ?? throw new InvalidOperationException("Zone exists.");
        source.QueryAccess = AuthZoneQueryAccess.UseSpecifiedNetworkACL;
        source.QueryAccessNetworkACL = [NetworkAccessControl.Parse("192.0.2.0/24")];

        AuthZoneInfo clone = zones.CloneZone("access-clone.test", "access-source.test");

        Assert.Equal(AuthZoneQueryAccess.UseSpecifiedNetworkACL, clone.QueryAccess);
        Assert.Equal(source.QueryAccessNetworkACL, clone.QueryAccessNetworkACL);
    }

    /// <summary>A forwarder clone keeps the options a forwarder has, not just whether it is disabled.</summary>
    [Fact]
    public async Task CloneForwarder_CopiesItsOptions()
    {
        await using Server server = Server.Create();
        AuthZoneManager zones = server.Zones;
        AuthZoneInfo source = zones.CreateForwarderZone("fwd-options.test", DnsTransportProtocol.Udp, "192.0.2.53",
            false, DnsForwarderRecordProxyType.DefaultProxy, null, 0, null, null, null)
            ?? throw new InvalidOperationException("Zone exists.");
        SetOptions(source, "fwd-options.test");

        AuthZoneInfo clone = zones.CloneZone("fwd-options-clone.test", "fwd-options.test");

        AssertOptions(clone, "fwd-options-clone.test");
        DnsSOARecordData soa = (DnsSOARecordData)Assert.Single(
            zones.GetRecords("fwd-options-clone.test", "fwd-options-clone.test", DnsResourceRecordType.SOA)
        ).RDATA;
        Assert.Equal("invalid", soa.ResponsiblePerson);
    }

    /// <summary>Options both primary and forwarder zones take, for the copy tests.</summary>
    private static void SetOptions(AuthZoneInfo zone, string zoneName)
    {
        zone.Disabled = true;
        zone.QueryAccess = AuthZoneQueryAccess.UseSpecifiedNetworkACL;
        zone.QueryAccessNetworkACL = [NetworkAccessControl.Parse("192.0.2.0/24")];
        zone.ZoneTransfer = AuthZoneTransfer.UseSpecifiedNetworkACL;
        zone.ZoneTransferNetworkACL = [NetworkAccessControl.Parse("198.51.100.0/24")];
        zone.ZoneTransferTsigKeyNames = new HashSet<string> { "xfr-key" };
        zone.Notify = AuthZoneNotify.SpecifiedNameServers;
        zone.NotifyNameServers = [IPAddress.Parse("192.0.2.53")];
        zone.Update = AuthZoneUpdate.UseSpecifiedNetworkACL;
        zone.UpdateNetworkACL = [NetworkAccessControl.Parse("203.0.113.0/24")];
        zone.UpdateSecurityPolicies =
            new Dictionary<string, IReadOnlyDictionary<string, IReadOnlyList<DnsResourceRecordType>>>
        {
            ["update-key"] = new Dictionary<string, IReadOnlyList<DnsResourceRecordType>>
            {
                ["*." + zoneName] = [DnsResourceRecordType.A],
            },
        };
    }

    private static void AssertOptions(AuthZoneInfo zone, string zoneName)
    {
        Assert.True(zone.Disabled);
        Assert.Equal(AuthZoneQueryAccess.UseSpecifiedNetworkACL, zone.QueryAccess);
        Assert.Equal([NetworkAccessControl.Parse("192.0.2.0/24")], zone.QueryAccessNetworkACL);
        Assert.Equal(AuthZoneTransfer.UseSpecifiedNetworkACL, zone.ZoneTransfer);
        Assert.Equal([NetworkAccessControl.Parse("198.51.100.0/24")], zone.ZoneTransferNetworkACL);
        Assert.Equal(["xfr-key"], zone.ZoneTransferTsigKeyNames);
        Assert.Equal(AuthZoneNotify.SpecifiedNameServers, zone.Notify);
        Assert.Equal([IPAddress.Parse("192.0.2.53")], zone.NotifyNameServers);
        Assert.Equal(AuthZoneUpdate.UseSpecifiedNetworkACL, zone.Update);
        Assert.Equal([NetworkAccessControl.Parse("203.0.113.0/24")], zone.UpdateNetworkACL);
        Assert.NotNull(zone.UpdateSecurityPolicies);
        Assert.Equal(["*." + zoneName], zone.UpdateSecurityPolicies["update-key"].Keys);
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

        public DnsServer Dns => _server;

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
