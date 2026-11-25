using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using DnsServerCore.Auth;
using DnsServerCore.Dns.ResourceRecords;
using DnsServerCore.Dns.ZoneManagers;
using DnsServerCore.Dns.Zones;
using DnsServerCore.Tests.Auth;
using TechnitiumLibrary.Net.Dns;
using TechnitiumLibrary.Net.Dns.ResourceRecords;
using Xunit;
using static DnsServerCore.Tests.Api.ZoneCalls;

namespace DnsServerCore.Tests.Api;

/// <summary>
/// The records API's <c>ptr</c> option on A and AAAA records: the PTR record it writes, the reverse zone it makes,
/// the grants it needs, and what deleting or changing the address record does to the PTR, as upstream's API did.
/// Each test uses its own address block, since reverse zones are shared by the class's server.
/// </summary>
public sealed class ZoneRecordPtrTests : IClassFixture<RunningWebService>
{
    private readonly WebServiceHarness _web;

    public ZoneRecordPtrTests(RunningWebService running)
    {
        _web = running.Harness;
    }

    private AuthZoneManager Zones => _web.DnsServer.AuthZoneManager;

    [Fact]
    public async Task AnARecordWithPtr_PointsItsAddressBack_InTheReverseZoneThatCoversIt()
    {
        await CreatePrimaryAsync(_web, "ptr-existing.test");
        await CreatePrimaryAsync(_web, "10.0.192.in-addr.arpa");
        int zones = Zones.GetAllZones().Count;

        JsonElement added = (await AddAsync("ptr-existing.test", "host", "A", "192.0.10.7", ttl: 600, expiry: 3600))
            .Expect(HttpStatusCode.Created).Json;

        Assert.Equal("host", added.GetProperty("name").GetString());
        DnsResourceRecord ptr = Assert.Single(PtrsAt("10.0.192.in-addr.arpa", "7.10.0.192.in-addr.arpa"));
        Assert.Equal("host.ptr-existing.test", ((DnsPTRRecordData)ptr.RDATA).Domain);
        Assert.Equal(600u, ptr.OriginalTtlValue);
        Assert.Equal(3600u, ptr.GetAuthGenericRecordInfo().ExpiryTtl);
        Assert.Equal(zones, Zones.GetAllZones().Count);
    }

    [Fact]
    public async Task WithNoReverseZone_TheIpv4Slash24IsMade_AndGrantedToTheCreator()
    {
        await CreatePrimaryAsync(_web, "ptr-create.test");
        string session = await UserSessionAsync(_web, "ptr-creator", PermissionFlag.ViewModify);
        GrantZone(_web, "ptr-create.test", "ptr-creator", PermissionFlag.ViewModify);
        Assert.Null(Zones.GetAuthZoneInfo("11.0.192.in-addr.arpa"));

        (await AddAsync("ptr-create.test", "printer", "A", "192.0.11.80", session: session))
            .Expect(HttpStatusCode.Created);

        AuthZoneInfo? reverse = Zones.GetAuthZoneInfo("11.0.192.in-addr.arpa");
        Assert.NotNull(reverse);
        Assert.Equal(AuthZoneType.Primary, reverse.Type);
        DnsResourceRecord ptr = Assert.Single(PtrsAt(reverse.Name, "80.11.0.192.in-addr.arpa"));
        Assert.Equal("printer.ptr-create.test", ((DnsPTRRecordData)ptr.RDATA).Domain);
        Assert.True(_web.AuthManager.IsPermitted(
            PermissionSection.Zones,
            reverse.Name,
            UserNamed(_web, "ptr-creator"),
            PermissionFlag.ViewModifyDelete
        ));
    }

    [Fact]
    public async Task AnAaaaRecordWithPtr_MakesTheSlash64ReverseZone_AndANibblePtr()
    {
        await CreatePrimaryAsync(_web, "ptr-six.test");

        (await AddAsync("ptr-six.test", "nas", "AAAA", "2001:db8:5::9")).Expect(HttpStatusCode.Created);

        const string reverse = "0.0.0.0.5.0.0.0.8.b.d.0.1.0.0.2.ip6.arpa";
        Assert.NotNull(Zones.GetAuthZoneInfo(reverse));
        DnsResourceRecord ptr = Assert.Single(PtrsAt(reverse, "9.0.0.0.0.0.0.0.0.0.0.0.0.0.0.0." + reverse));
        Assert.Equal("nas.ptr-six.test", ((DnsPTRRecordData)ptr.RDATA).Domain);
    }

    [Fact]
    public async Task WithoutModifyOnTheReverseZone_TheAddIsRefusedNamingIt_AndNothingChanges()
    {
        await CreatePrimaryAsync(_web, "ptr-refused.test");
        await CreatePrimaryAsync(_web, "12.0.192.in-addr.arpa");
        string session = await UserSessionAsync(_web, "ptr-refused", PermissionFlag.ViewModifyDelete);
        GrantZone(_web, "ptr-refused.test", "ptr-refused", PermissionFlag.ViewModifyDelete);
        GrantZone(_web, "12.0.192.in-addr.arpa", "ptr-refused", PermissionFlag.View);

        AssertForbidden(
            await AddAsync("ptr-refused.test", "host", "A", "192.0.12.5", session: session),
            "modify",
            "12.0.192.in-addr.arpa"
        );

        Assert.Empty(Zones.GetRecords("ptr-refused.test", "host.ptr-refused.test", DnsResourceRecordType.A));
        Assert.Empty(PtrsAt("12.0.192.in-addr.arpa", "5.12.0.192.in-addr.arpa"));
    }

    [Fact]
    public async Task PtrOnAnotherType_IsRefusedUnderPtr()
    {
        await CreatePrimaryAsync(_web, "ptr-type.test");
        JsonObject body = ZoneRecordTests.Body("alias", "CNAME", """{"target":"host.example"}""");
        body["ptr"] = true;

        Assert.Equal(["ptr"], RefusedFields(await AsAdminAsync(_web, HttpMethod.Post, Records("ptr-type.test"), body)));
    }

    [Fact]
    public async Task DeletingTheAddressRecord_DeletesThePtrPointingAtIt_AndLeavesOthersAtTheAddress()
    {
        await CreatePrimaryAsync(_web, "ptr-delete.test");
        string id = IdOf((await AddAsync("ptr-delete.test", "host", "A", "192.0.13.4"))
            .Expect(HttpStatusCode.Created).Json);
        const string reverse = "13.0.192.in-addr.arpa";
        const string ptrName = "4.13.0.192.in-addr.arpa";
        (await AsAdminAsync(_web, HttpMethod.Post, Records(reverse),
            ZoneRecordTests.Body("4", "PTR", """{"target":"other.example"}"""))).Expect(HttpStatusCode.Created);

        (await AsAdminAsync(_web, HttpMethod.Delete, Records("ptr-delete.test") + "/" + id))
            .Expect(HttpStatusCode.NoContent);

        DnsResourceRecord left = Assert.Single(PtrsAt(reverse, ptrName));
        Assert.Equal("other.example", ((DnsPTRRecordData)left.RDATA).Domain);
    }

    [Fact]
    public async Task WithoutDeleteOnTheReverseZone_DeletingTheAddressRecord_LeavesThePtr()
    {
        await CreatePrimaryAsync(_web, "ptr-keep.test");
        string id = IdOf((await AddAsync("ptr-keep.test", "host", "A", "192.0.14.4"))
            .Expect(HttpStatusCode.Created).Json);
        string session = await UserSessionAsync(_web, "ptr-keeper", PermissionFlag.ViewModifyDelete);
        GrantZone(_web, "ptr-keep.test", "ptr-keeper", PermissionFlag.ViewModifyDelete);
        GrantZone(_web, "14.0.192.in-addr.arpa", "ptr-keeper", PermissionFlag.ViewModify);

        (await _web.V1Async(HttpMethod.Delete, Records("ptr-keep.test") + "/" + id, session: session))
            .Expect(HttpStatusCode.NoContent);

        Assert.Single(PtrsAt("14.0.192.in-addr.arpa", "4.14.0.192.in-addr.arpa"));
    }

    [Fact]
    public async Task ChangingTheAddressWithPtr_MovesThePtr_AndWithoutPtr_LeavesIt()
    {
        await CreatePrimaryAsync(_web, "ptr-change.test");
        const string reverse = "15.0.192.in-addr.arpa";
        string id = IdOf((await AddAsync("ptr-change.test", "host", "A", "192.0.15.1"))
            .Expect(HttpStatusCode.Created).Json);
        (await AsAdminAsync(_web, HttpMethod.Post, Records(reverse),
            ZoneRecordTests.Body("1", "PTR", """{"target":"second.example"}"""))).Expect(HttpStatusCode.Created);

        JsonObject moved = AddressBody("web", "A", "192.0.15.2", ptr: true);
        id = IdOf((await AsAdminAsync(_web, HttpMethod.Put, Records("ptr-change.test") + "/" + id, moved))
            .Expect(HttpStatusCode.OK).Json);

        // As upstream's API did, every PTR record at the old address goes, not only the one naming the record.
        Assert.Empty(PtrsAt(reverse, "1.15.0.192.in-addr.arpa"));
        DnsResourceRecord ptr = Assert.Single(PtrsAt(reverse, "2.15.0.192.in-addr.arpa"));
        Assert.Equal("web.ptr-change.test", ((DnsPTRRecordData)ptr.RDATA).Domain);

        JsonObject unlinked = AddressBody("web", "A", "192.0.15.3", ptr: false);
        id = IdOf((await AsAdminAsync(_web, HttpMethod.Put, Records("ptr-change.test") + "/" + id, unlinked))
            .Expect(HttpStatusCode.OK).Json);
        Assert.Single(PtrsAt(reverse, "2.15.0.192.in-addr.arpa"));
        Assert.Empty(PtrsAt(reverse, "3.15.0.192.in-addr.arpa"));

        (await AsAdminAsync(_web, HttpMethod.Patch, Records("ptr-change.test") + "/" + id, new { enabled = false }))
            .Expect(HttpStatusCode.OK);
        Assert.Single(PtrsAt(reverse, "2.15.0.192.in-addr.arpa"));
    }

    [Fact]
    public async Task ChangingWithPtr_WithoutDeleteOnTheOldReverseZone_IsRefusedNamingIt_AndNothingChanges()
    {
        await CreatePrimaryAsync(_web, "ptr-move.test");
        string id = IdOf((await AddAsync("ptr-move.test", "host", "A", "192.0.16.1"))
            .Expect(HttpStatusCode.Created).Json);
        await CreatePrimaryAsync(_web, "17.0.192.in-addr.arpa");
        string session = await UserSessionAsync(_web, "ptr-mover", PermissionFlag.ViewModifyDelete);
        GrantZone(_web, "ptr-move.test", "ptr-mover", PermissionFlag.ViewModifyDelete);
        GrantZone(_web, "16.0.192.in-addr.arpa", "ptr-mover", PermissionFlag.ViewModify);
        GrantZone(_web, "17.0.192.in-addr.arpa", "ptr-mover", PermissionFlag.ViewModify);

        JsonObject moved = AddressBody("host", "A", "192.0.17.1", ptr: true);
        AssertForbidden(
            await _web.V1Async(HttpMethod.Put, Records("ptr-move.test") + "/" + id, moved, session),
            "delete",
            "16.0.192.in-addr.arpa"
        );

        Assert.Single(Zones.GetRecords("ptr-move.test", "host.ptr-move.test", DnsResourceRecordType.A));
        Assert.Single(PtrsAt("16.0.192.in-addr.arpa", "1.16.0.192.in-addr.arpa"));
        Assert.Empty(PtrsAt("17.0.192.in-addr.arpa", "1.17.0.192.in-addr.arpa"));
    }

    [Fact]
    public async Task ChangingWithPtr_ByATokenWithoutZonesDelete_IsRefused_ThoughItsMakerHoldsDelete()
    {
        await CreatePrimaryAsync(_web, "ptr-token.test");
        string id = IdOf((await AddAsync("ptr-token.test", "host", "A", "192.0.18.1"))
            .Expect(HttpStatusCode.Created).Json);
        string token = (await _web.V1Async(
                HttpMethod.Post,
                "tokens",
                new { name = "ptr-modify", permissions = new { zones = WebServiceHarness.Flags(true, true) } },
                await _web.AdminSessionAsync()
            ))
            .Expect(HttpStatusCode.Created).Json.GetProperty("token").GetString() ?? "";

        JsonObject moved = AddressBody("host", "A", "192.0.18.2", ptr: true);
        AssertForbidden(
            await _web.V1WithTokenAsync(HttpMethod.Put, Records("ptr-token.test") + "/" + id, token, moved),
            "delete",
            "18.0.192.in-addr.arpa"
        );

        Assert.Single(PtrsAt("18.0.192.in-addr.arpa", "1.18.0.192.in-addr.arpa"));
        Assert.Empty(PtrsAt("18.0.192.in-addr.arpa", "2.18.0.192.in-addr.arpa"));
    }

    private static string Records(string zone) => "zones/" + zone + "/records";

    private static string IdOf(JsonElement record) => record.GetProperty("id").GetString() ?? "";

    private static JsonObject AddressBody(string name, string type, string address, bool ptr, long? expiry = null)
    {
        JsonObject body = ZoneRecordTests.Body(name, type, JsonSerializer.Serialize(new { address }));
        body["ptr"] = ptr;
        if (expiry is long seconds)
            body["expirySeconds"] = seconds;

        return body;
    }

    /// <summary>Adds an A or AAAA record with <c>ptr: true</c>, as the admin unless a session is given.</summary>
    private async Task<V1Reply> AddAsync(
        string zone,
        string name,
        string type,
        string address,
        long ttl = 300,
        long? expiry = null,
        string? session = null
    )
    {
        JsonObject body = AddressBody(name, type, address, ptr: true, expiry);
        body["ttl"] = ttl;
        return await _web.V1Async(HttpMethod.Post, Records(zone), body, session ?? await _web.AdminSessionAsync());
    }

    private DnsResourceRecord[] PtrsAt(string zone, string name) =>
        [.. Zones.GetRecords(zone, name, DnsResourceRecordType.PTR)];
}
