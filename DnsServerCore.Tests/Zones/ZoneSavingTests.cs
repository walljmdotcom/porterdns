using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Threading.Tasks;
using DnsServerCore.Dns;
using DnsServerCore.Dns.ZoneManagers;
using DnsServerCore.Dns.Zones;
using DnsServerCore.Tests.Config;
using TechnitiumLibrary.Net;
using TechnitiumLibrary.Net.Dns;
using TechnitiumLibrary.Net.Dns.ResourceRecords;
using Xunit;

namespace DnsServerCore.Tests.Zones;

/// <summary>
/// Every change to a zone, through the zone manager's methods or a zone's option setters, waits to be saved without
/// the caller asking. The one save an API request awaits then writes it, and porter.db holds what memory holds.
/// </summary>
public sealed class ZoneSavingTests
{
    private const string Zone = "saving.test";
    private const string Host = "host." + Zone;

    private delegate void Change(AuthZoneManager zones, AuthZoneInfo zone);

    private static readonly Dictionary<string, Change> PrimaryChanges = new(StringComparer.Ordinal)
    {
        ["SetRecords"] = static (zones, _) => zones.SetRecords(Zone, [A("192.0.2.7"), A("192.0.2.8")]),
        ["SetRecord"] = static (zones, _) => zones.SetRecord(Zone, A("192.0.2.7")),
        ["AddRecord"] = static (zones, _) => zones.AddRecord(Zone, A("192.0.2.7")),
        ["UpdateRecord"] = static (zones, _) => zones.UpdateRecord(Zone, A("192.0.2.1"), A("192.0.2.7")),
        ["DeleteRecord"] = static (zones, _) => zones.DeleteRecord(Zone, A("192.0.2.1")),
        ["DeleteRecords"] = static (zones, _) => zones.DeleteRecords(Zone, Host, DnsResourceRecordType.A),
        ["DeleteZone"] = static (zones, _) => zones.DeleteZone(Zone),
        [nameof(AuthZoneInfo.Disabled)] = static (_, zone) => zone.Disabled = true,
        [nameof(AuthZoneInfo.QueryAccess)] = static (_, zone) => zone.QueryAccess = AuthZoneQueryAccess.Deny,
        [nameof(AuthZoneInfo.QueryAccessNetworkACL)] = static (_, zone) => zone.QueryAccessNetworkACL = Acl(),
        [nameof(AuthZoneInfo.ZoneTransfer)] = static (_, zone) => zone.ZoneTransfer = AuthZoneTransfer.Deny,
        [nameof(AuthZoneInfo.ZoneTransferNetworkACL)] = static (_, zone) => zone.ZoneTransferNetworkACL = Acl(),
        [nameof(AuthZoneInfo.ZoneTransferTsigKeyNames)] =
            static (_, zone) => zone.ZoneTransferTsigKeyNames = new HashSet<string>(["key.test"]),
        [nameof(AuthZoneInfo.Notify)] = static (_, zone) => zone.Notify = AuthZoneNotify.None,
        [nameof(AuthZoneInfo.NotifyNameServers)] =
            static (_, zone) => zone.NotifyNameServers = [IPAddress.Parse("192.0.2.53")],
        [nameof(AuthZoneInfo.Update)] = static (_, zone) => zone.Update = AuthZoneUpdate.Allow,
        [nameof(AuthZoneInfo.UpdateNetworkACL)] = static (_, zone) => zone.UpdateNetworkACL = Acl(),
        [nameof(AuthZoneInfo.UpdateSecurityPolicies)] = static (_, zone) => zone.UpdateSecurityPolicies =
            new Dictionary<string, IReadOnlyDictionary<string, IReadOnlyList<DnsResourceRecordType>>>
            {
                ["key.test"] = new Dictionary<string, IReadOnlyList<DnsResourceRecordType>>
                {
                    [Host] = [DnsResourceRecordType.A],
                },
            },
    };

    private static readonly Dictionary<string, Change> SecondaryChanges = new(StringComparer.Ordinal)
    {
        [nameof(AuthZoneInfo.PrimaryNameServerAddresses)] =
            static (_, zone) => zone.PrimaryNameServerAddresses = [NameServerAddress.Parse("127.0.0.1:2")],
        [nameof(AuthZoneInfo.PrimaryZoneTransferProtocol)] =
            static (_, zone) => zone.PrimaryZoneTransferProtocol = DnsTransportProtocol.Tls,
        [nameof(AuthZoneInfo.PrimaryZoneTransferTsigKeyName)] =
            static (_, zone) => zone.PrimaryZoneTransferTsigKeyName = "key.test",
        [nameof(AuthZoneInfo.ValidateZone)] = static (_, zone) => zone.ValidateZone = true,
    };

    public static TheoryData<string> PrimaryCases => [.. PrimaryChanges.Keys];

    public static TheoryData<string> SecondaryCases => [.. SecondaryChanges.Keys];

    [Theory]
    [MemberData(nameof(PrimaryCases))]
    public async Task APrimaryZoneChange_IsWrittenByTheSaveOfPendingZones(string change)
    {
        using ConfigFolder folder = new();
        await using LogManager log = new(false, folder.Path);
        await using DnsServer server = ServerConfigCompatibilityTests.NewServer(folder, log);
        await ZoneStore.OpenAsync(server, folder.Path);
        AuthZoneManager zones = server.AuthZoneManager;

        AuthZoneInfo zone = zones.CreatePrimaryZone(Zone, false) ?? throw new InvalidOperationException("Exists.");
        zones.AddRecord(Zone, A("192.0.2.1"));

        await AssertChangeIsSavedAsync(folder, log, zones, () => PrimaryChanges[change](zones, zone));
    }

    [Theory]
    [MemberData(nameof(SecondaryCases))]
    public async Task ASecondaryZoneOption_IsWrittenByTheSaveOfPendingZones(string change)
    {
        using ConfigFolder folder = new();
        await using LogManager log = new(false, folder.Path);
        await using DnsServer server = ServerConfigCompatibilityTests.NewServer(folder, log);
        await ZoneStore.OpenAsync(server, folder.Path);
        AuthZoneManager zones = server.AuthZoneManager;

        // Port 1 refuses at once, so the refresh the zone starts fails without waiting.
        AuthZoneInfo zone = await zones.CreateSecondaryZoneAsync(Zone, "127.0.0.1:1", ignoreSoaFailure: true)
            ?? throw new InvalidOperationException("Exists.");

        await AssertChangeIsSavedAsync(folder, log, zones, () => SecondaryChanges[change](zones, zone));
    }

    /// <summary>
    /// A new setter on <see cref="AuthZoneInfo"/> needs a case above, which fails until the setter marks its zone.
    /// </summary>
    [Fact]
    public void EveryZoneOptionSetter_HasACase()
    {
        IEnumerable<string> setters = typeof(AuthZoneInfo)
            .GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(static property => property.SetMethod is { IsPublic: true })
            .Select(static property => property.Name);

        Assert.Empty(setters.Except(PrimaryChanges.Keys).Except(SecondaryChanges.Keys));
    }

    /// <summary>
    /// Saves the zone as it is, makes the change, awaits the save of pending zones, and checks that another server
    /// opened on the same porter.db reads what this one holds, which differs from before the change.
    /// </summary>
    private static async Task AssertChangeIsSavedAsync(
        ConfigFolder folder,
        LogManager log,
        AuthZoneManager zones,
        Action change
    )
    {
        await zones.SavePendingZonesAsync();
        List<string> before = Lines(zones);

        change();
        await zones.SavePendingZonesAsync();
        List<string> after = Lines(zones);
        Assert.NotEqual(before, after);

        await using DnsServer reader = ServerConfigCompatibilityTests.NewServer(folder, log);
        await ZoneStore.OpenAsync(reader, folder.Path);
        Assert.Equal(after, Lines(reader.AuthZoneManager));
    }

    private static List<string> Lines(AuthZoneManager zones) =>
        zones.GetAuthZoneInfo(Zone) is null ? ["no zone"] : ZoneStore.Describe(zones, Zone);

    private static DnsResourceRecord A(string address) =>
        new(Host, DnsResourceRecordType.A, DnsClass.IN, 300, new DnsARecordData(IPAddress.Parse(address)));

    private static NetworkAccessControl[] Acl() => [NetworkAccessControl.Parse("192.0.2.0/24")];
}
