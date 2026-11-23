using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using DnsServerCore.Api;
using DnsServerCore.Auth;
using DnsServerCore.Dhcp;
using DnsServerCore.Dns.ZoneManagers;
using DnsServerCore.Tests.Auth;
using DnsServerCore.Tests.Devices;
using DnsServerCore.Tests.Dhcp;
using TechnitiumLibrary.Net.Dns.ResourceRecords;
using Xunit;

namespace DnsServerCore.Tests.Api;

/// <summary>
/// A running web service whose DHCP server sees one static interface, <see cref="DhcpHarness.ServerAddress"/> on
/// <see cref="DhcpHarness.InterfaceIndex"/>, and binds no socket.
/// </summary>
public sealed class DhcpWebService : IAsyncLifetime
{
    private WebServiceHarness? _harness;

    internal FakeDhcpNetwork Network { get; } = new();

    internal FakeArpSource Arp { get; } = new();

    internal WebServiceHarness Harness => _harness ?? throw new InvalidOperationException("Not initialized.");

    public async ValueTask InitializeAsync()
    {
        Network.SetInterfaces(StaticInterface);
        _harness = await WebServiceHarness.StartAsync(arp: Arp, dhcpNetwork: Network);
    }

    internal static InterfaceAddress StaticInterface =>
        FakeDhcpNetwork.Static(DhcpHarness.ServerAddress, DhcpHarness.InterfaceIndex);

    public async ValueTask DisposeAsync()
    {
        if (_harness is not null)
            await _harness.DisposeAsync();
    }
}

/// <summary>
/// /api/v1/dhcp: scopes, leases, reservations, and declined addresses; the checks on what a scope holds; that every
/// write leaves rows in porter.db that load to the same scope; and the dhcp section's flags for a session and a token.
/// Every test uses its own subnet, except that scopes on the fake interface's subnet are deleted when the test ends.
/// </summary>
public sealed class DhcpApiTests : IClassFixture<DhcpWebService>
{
    private const string ClientMac = "3C:24:F0:00:02:01";
    private const string AppJson = "application/json";

    private readonly WebServiceHarness _web;
    private readonly FakeDhcpNetwork _network;
    private readonly FakeArpSource _arp;

    public DhcpApiTests(DhcpWebService running)
    {
        _web = running.Harness;
        _network = running.Network;
        _arp = running.Arp;
    }

    private IApiHost Host => _web.WebService;

    [Fact]
    public async Task AFullScope_RoundTripsThroughCreateAndRead_AndPorterDb()
    {
        Dictionary<string, object?> body = FullBody();

        JsonElement created = (await AdminAsync(HttpMethod.Post, "dhcp/scopes", body))
            .Expect(HttpStatusCode.Created).Json;

        Assert.Equal(
            [
                "name", "enabled", "interfaceAddress", "firstAddress", "lastAddress", "subnetMask", "router",
                "exclusions", "leaseSeconds", "offerDelayMs", "pingCheck", "useThisServer", "dnsServers",
                "domainName", "searchDomains", "ntpServers", "ntpServerNames", "addToZone", "addToZoneTtl",
                "addToZoneOverwrite", "reservedOnly", "reservations", "staticRoutes", "bootServerAddress",
                "bootServerName", "bootFile", "tftpServers", "winsServers", "capwapControllers", "vendorInfo",
                "customOptions", "blockLocallyAdministeredMacs", "ignoreClientIdentifier",
            ],
            created.EnumerateObject().Select(static field => field.Name)
        );
        Assert.False(created.GetProperty("enabled").GetBoolean());
        Assert.Equal(JsonValueKind.Null, created.GetProperty("interfaceAddress").ValueKind);

        JsonElement sent = JsonSerializer.SerializeToElement(body, JsonSerializerOptions.Web);
        foreach (JsonProperty field in sent.EnumerateObject())
            ZoneCalls.AssertJson(field.Value.GetRawText(), created.GetProperty(field.Name));

        ZoneCalls.AssertJson(
            created.GetRawText(),
            (await AdminAsync(HttpMethod.Get, "dhcp/scopes/Full")).Expect(HttpStatusCode.OK).Json
        );
        await AssertSavedAsync("Full");

        // The console duplicates a scope by posting what it read under another name and range.
        JsonObject copy = JsonNode.Parse(created.GetRawText())?.AsObject() ?? throw new InvalidOperationException();
        copy["name"] = "Full copy";
        copy["firstAddress"] = "10.41.0.10";
        copy["lastAddress"] = "10.41.0.200";
        copy["router"] = "10.41.0.1";
        copy["exclusions"] = new JsonArray();
        copy["reservations"] = new JsonArray();
        (await AdminAsync(HttpMethod.Post, "dhcp/scopes", Json(copy))).Expect(HttpStatusCode.Created);
        await AssertSavedAsync("Full copy");
    }

    [Fact]
    public async Task TheList_CountsAddressesByUse_AndNamesEveryField()
    {
        Dictionary<string, object?> body = Body("Counts", "10.42.0.10", "10.42.0.29");
        body["exclusions"] = new[]
        {
            new { firstAddress = "10.42.0.10", lastAddress = "10.42.0.14" },
            new { firstAddress = "10.42.0.12", lastAddress = "10.42.0.16" },
        };
        body["reservations"] = new[]
        {
            Reservation("3C:24:F0:00:42:01", "10.42.0.20"),
            Reservation("3C:24:F0:00:42:02", "10.42.0.21"),
        };
        body["router"] = "10.42.0.1";
        body["addToZone"] = true;
        body["domainName"] = "counts.example";
        (await AdminAsync(HttpMethod.Post, "dhcp/scopes", body)).Expect(HttpStatusCode.Created);

        JsonElement scope = Assert.Single(
            (await AdminAsync(HttpMethod.Get, "dhcp/scopes")).Expect(HttpStatusCode.OK).Json.GetProperty("items")
                .EnumerateArray(),
            static item => item.GetProperty("name").GetString() == "Counts"
        );

        Assert.Equal(
            [
                "name", "enabled", "firstAddress", "lastAddress", "router", "leaseSeconds", "addToZone", "domainName",
                "counts",
            ],
            scope.EnumerateObject().Select(static field => field.Name)
        );
        Assert.Equal("10.42.0.1", scope.GetProperty("router").GetString());
        Assert.Equal(86400, scope.GetProperty("leaseSeconds").GetInt64());
        Assert.True(scope.GetProperty("addToZone").GetBoolean());
        Assert.Equal("counts.example", scope.GetProperty("domainName").GetString());
        ZoneCalls.AssertJson(
            """{"dynamic":0,"reserved":2,"excluded":7,"free":11}""",
            scope.GetProperty("counts")
        );
    }

    public static TheoryData<string, string, string> BadFields =>
        new()
        {
            { "name", "\"a/b\"", "name" },
            { "name", "\"a\\\\b\"", "name" },
            { "name", "\"a:b\"", "name" },
            { "name", "\"..\"", "name" },
            { "name", "\" lead\"", "name" },
            { "name", "\"trail.\"", "name" },
            { "name", "\"tab\\there\"", "name" },
            { "name", "\"" + new string('n', 65) + "\"", "name" },
            { "name", "\"\"", "name" },
            { "name", "null", "name" },
            { "firstAddress", "\"10.1\"", "firstAddress" },
            { "firstAddress", "\"fd00::10\"", "firstAddress" },
            { "firstAddress", "\"10.43.0.0\"", "firstAddress" },
            { "firstAddress", "null", "firstAddress" },
            { "lastAddress", "\"10.43.0.5\"", "lastAddress" },
            { "lastAddress", "\"10.43.1.20\"", "lastAddress" },
            { "lastAddress", "\"10.43.0.255\"", "lastAddress" },
            { "lastAddress", "\"10.43.0.10\"", "lastAddress" },
            { "subnetMask", "\"255.0.255.0\"", "subnetMask" },
            { "subnetMask", "\"255.255.255.254\"", "subnetMask" },
            { "subnetMask", "\"0.0.0.0\"", "subnetMask" },
            { "router", "\"10.44.0.1\"", "router" },
            { "router", "\"0.0.0.0\"", "router" },
            { "router", "\"10.43.0.255\"", "router" },
            { "exclusions", Ranges(("10.43.0.5", "10.43.0.12")), "exclusions[0].firstAddress" },
            { "exclusions", Ranges(("10.43.0.15", "10.43.0.30")), "exclusions[0].lastAddress" },
            { "exclusions", Ranges(("10.43.0.15", "10.43.0.12")), "exclusions[0].lastAddress" },
            { "exclusions", "[{\"lastAddress\":\"10.43.0.12\"}]", "exclusions[0].firstAddress" },
            { "exclusions", "null", "exclusions" },
            { "exclusions", Ranges([.. Enumerable.Repeat(("10.43.0.11", "10.43.0.11"), 256)]), "exclusions" },
            { "reservations", Reservations(("3C:24:F0:00:43:01", "10.43.0.30")), "reservations[0].address" },
            { "reservations", Reservations(("3C:24:F0:00:43:01", "10.43.0.12")), "reservations[0].address" },
            {
                "reservations",
                Reservations(("3C:24:F0:00:43:01", "10.43.0.15"), ("3c-24-f0-00-43-01", "10.43.0.16")),
                "reservations[1].mac"
            },
            {
                "reservations",
                Reservations(("3C:24:F0:00:43:01", "10.43.0.15"), ("3C:24:F0:00:43:02", "10.43.0.15")),
                "reservations[1].address"
            },
            { "reservations", Reservations(("01:00:5E:00:00:01", "10.43.0.15")), "reservations[0].mac" },
            { "reservations", Reservations(("3C:24:F0:00:43", "10.43.0.15")), "reservations[0].mac" },
            { "reservations", ReservationWith(hostname: new string('h', 256)), "reservations[0].hostname" },
            { "reservations", ReservationWith(comment: "a\u0007b"), "reservations[0].comment" },
            { "leaseSeconds", "90", "leaseSeconds" },
            { "leaseSeconds", "30", "leaseSeconds" },
            { "leaseSeconds", "86400000", "leaseSeconds" },
            { "offerDelayMs", "70000", "offerDelayMs" },
            { "pingCheck", "null", "pingCheck" },
            { "pingCheck", "{\"enabled\":true,\"timeoutMs\":1000,\"retries\":0}", "pingCheck.retries" },
            { "pingCheck", "{\"enabled\":null,\"timeoutMs\":1000,\"retries\":1}", "pingCheck.enabled" },
            { "useThisServer", "null", "useThisServer" },
            { "dnsServers", "[\"dns.example\"]", "dnsServers" },
            { "dnsServers", Serialize(Enumerable.Repeat("10.43.0.2", 255)), "dnsServers" },
            { "domainName", "\"bad..name\"", "domainName" },
            { "searchDomains", "[\"\"]", "searchDomains" },
            { "searchDomains", "[\"-x-..y\"]", "searchDomains" },
            { "ntpServers", "[\"10.43\"]", "ntpServers" },
            { "ntpServerNames", "null", "ntpServerNames" },
            { "addToZone", "null", "addToZone" },
            { "addToZoneTtl", "-1", "addToZoneTtl" },
            { "staticRoutes", Route("10.0.0.1/8", "10.43.0.1"), "staticRoutes[0].destination" },
            { "staticRoutes", Route("10.0.0.0/33", "10.43.0.1"), "staticRoutes[0].destination" },
            { "staticRoutes", Route("10.0.0.0", "10.43.0.1"), "staticRoutes[0].destination" },
            { "staticRoutes", Route("10.0.0.0/8", null), "staticRoutes[0].router" },
            { "bootServerAddress", "\"boot.example\"", "bootServerAddress" },
            { "bootServerName", "\"" + new string('b', 64) + "\"", "bootServerName" },
            { "bootFile", "\"café.efi\"", "bootFile" },
            { "tftpServers", "[null]", "tftpServers" },
            { "winsServers", "[\"::1\"]", "winsServers" },
            { "capwapControllers", "null", "capwapControllers" },
            { "vendorInfo", VendorInfo(("x", "0Z")), "vendorInfo[0].information" },
            { "vendorInfo", VendorInfo(("x", "ABC")), "vendorInfo[0].information" },
            { "vendorInfo", VendorInfo(("x", new string('A', 512))), "vendorInfo[0].information" },
            { "vendorInfo", VendorInfo(("x", "01"), ("x", "02")), "vendorInfo[1].identifier" },
            { "vendorInfo", VendorInfo(("", "01")), "vendorInfo[0].identifier" },
            { "customOptions", "[{\"code\":0,\"value\":\"01\"}]", "customOptions[0].code" },
            { "customOptions", "[{\"code\":255,\"value\":\"01\"}]", "customOptions[0].code" },
            { "customOptions", "[{\"code\":252,\"value\":null}]", "customOptions[0].value" },
            { "blockLocallyAdministeredMacs", "null", "blockLocallyAdministeredMacs" },
            { "ignoreClientIdentifier", "null", "ignoreClientIdentifier" },
        };

    [Theory]
    [MemberData(nameof(BadFields))]
    public async Task ABadField_IsRefusedNamingIt_AndMakesNoScope(string field, string value, string errorField)
    {
        JsonObject body = BodyJson("Bad", "10.43.0.10", "10.43.0.20");
        body["exclusions"] = JsonNode.Parse("[{\"firstAddress\":\"10.43.0.11\",\"lastAddress\":\"10.43.0.13\"}]");
        body[field] = JsonNode.Parse(value);

        V1Reply reply = await AdminAsync(HttpMethod.Post, "dhcp/scopes", Json(body));

        Assert.Equal([errorField], ZoneCalls.RefusedFields(reply));
        Assert.DoesNotContain(Host.Dhcp.Scopes.Keys, static name => name.StartsWith("Bad", StringComparison.Ordinal));
        Assert.DoesNotContain(
            await ScopeStore.NamesAsync(Host.ConfigFolder),
            static name => name.StartsWith("Bad", StringComparison.Ordinal)
        );
    }

    [Fact]
    public async Task AReplaceThatFailsAnyCheck_ChangesNothing()
    {
        (await PostAsync("dhcp/scopes", Body("Steady", "10.45.0.10", "10.45.0.20"))).Expect(HttpStatusCode.Created);
        JsonElement before = (await GetAsync("dhcp/scopes/Steady")).Json;

        Dictionary<string, object?> body = Body("Steady", "10.45.0.10", "10.45.0.30");
        body["router"] = "10.99.0.1";
        Assert.Equal(["router"], ZoneCalls.RefusedFields(await PutAsync("dhcp/scopes/Steady", body)));

        ZoneCalls.AssertJson(before.GetRawText(), (await GetAsync("dhcp/scopes/Steady")).Json);
        await AssertSavedAsync("Steady");
    }

    public static TheoryData<string, string, string, string> MalformedBodies =>
        new()
        {
            { "POST", "dhcp/scopes", "not json", AppJson },
            { "POST", "dhcp/scopes", "[]", AppJson },
            { "POST", "dhcp/scopes", "{\"leaseSeconds\":\"3600\"}", AppJson },
            { "POST", "dhcp/scopes", "{\"reservations\":{}}", AppJson },
            { "POST", "dhcp/scopes", "{}", "text/plain" },
            { "PUT", "dhcp/scopes/Malformed", "{\"name\":", AppJson },
            { "PUT", "dhcp/scopes/Malformed", "null", AppJson },
            { "PATCH", "dhcp/scopes/Malformed", "[true]", AppJson },
            { "PATCH", "dhcp/scopes/Malformed", "{\"enabled\":true}", "text/plain" },
            { "POST", "dhcp/scopes/Malformed/reservations", "{", AppJson },
            { "POST", "dhcp/scopes/Malformed/reservations", "{\"mac\":42}", AppJson },
            { "PUT", "dhcp/scopes/Malformed/reservations/3C:24:F0:00:46:01", "\"x\"", AppJson },
        };

    /// <summary>JSON that isn't an object of the right shape is a 400; any other media type is a 415.</summary>
    [Theory]
    [MemberData(nameof(MalformedBodies))]
    public async Task AMalformedBody_IsRefusedBeforeAnythingChanges(
        string method,
        string path,
        string body,
        string mediaType
    )
    {
        await EnsureScopeAsync("Malformed", "10.46.0.10", "10.46.0.20");
        JsonElement before = (await GetAsync("dhcp/scopes/Malformed")).Json;

        StringContent content = new(body, Encoding.UTF8, mediaType);
        V1Reply reply = await AdminAsync(new HttpMethod(method), path, content);

        if (mediaType == AppJson)
            reply.Expect(HttpStatusCode.BadRequest, "bad-request");
        else
            reply.Expect(HttpStatusCode.UnsupportedMediaType, "unsupported-media-type");

        ZoneCalls.AssertJson(before.GetRawText(), (await GetAsync("dhcp/scopes/Malformed")).Json);
    }

    [Fact]
    public async Task NamesAndRanges_CantClash_AndARenameMovesTheStoredScope()
    {
        (await PostAsync("dhcp/scopes", Body("Old", "10.47.0.10", "10.47.0.20"))).Expect(HttpStatusCode.Created);

        AssertConflict(await PostAsync("dhcp/scopes", Body("Old", "10.48.0.10", "10.48.0.20")));
        AssertConflict(await PostAsync("dhcp/scopes", Body("old", "10.48.0.10", "10.48.0.20")));

        // The harness has upstream's Default scope, 192.168.1.1 to 192.168.1.254.
        V1Reply inside = await PostAsync("dhcp/scopes", Body("Inside", "192.168.1.50", "192.168.1.60"));
        Assert.Equal(["firstAddress"], ZoneCalls.RefusedFields(inside));
        Assert.Contains("Default", ZoneCalls.Messages(inside, "firstAddress")[0], StringComparison.Ordinal);
        V1Reply around = await PostAsync("dhcp/scopes", Body("Around", "10.47.0.5", "10.47.0.30"));
        Assert.Contains("Old", ZoneCalls.Messages(around, "firstAddress")[0], StringComparison.Ordinal);

        V1Reply badName = await PutAsync("dhcp/scopes/Old", Body("a|b", "10.47.0.10", "10.47.0.20"));
        Assert.Equal(["name"], ZoneCalls.RefusedFields(badName));
        AssertConflict(await PutAsync("dhcp/scopes/Old", Body("default", "10.47.0.10", "10.47.0.20")));

        JsonElement renamed = (await PutAsync("dhcp/scopes/Old", Body("New", "10.47.0.10", "10.47.0.25")))
            .Expect(HttpStatusCode.OK).Json;
        Assert.Equal("New", renamed.GetProperty("name").GetString());
        Assert.Equal("10.47.0.25", renamed.GetProperty("lastAddress").GetString());
        AssertNotFound(await GetAsync("dhcp/scopes/Old"));
        Assert.DoesNotContain("Old", await ScopeStore.NamesAsync(Host.ConfigFolder));
        await AssertSavedAsync("New");

        (await DeleteAsync("dhcp/scopes/New")).Expect(HttpStatusCode.NoContent);
        Assert.DoesNotContain("New", await ScopeStore.NamesAsync(Host.ConfigFolder));
        AssertNotFound(await GetAsync("dhcp/scopes/New"));
        AssertNotFound(await DeleteAsync("dhcp/scopes/New"));
        AssertNotFound(await PutAsync("dhcp/scopes/New", Body("New", "10.47.0.10", "10.47.0.25")));
    }

    [Fact]
    public async Task TurningAScopeOnAndOff_BindsOnItsInterface_AndReportsWhyItCant()
    {
        const string Path = "dhcp/scopes/Switch";
        object turnOn = new { enabled = true };
        (await PostAsync("dhcp/scopes", Body("Switch", "192.0.2.30", "192.0.2.40"))).Expect(HttpStatusCode.Created);
        try
        {
            JsonElement on = (await PatchAsync(Path, turnOn)).Expect(HttpStatusCode.OK).Json;
            Assert.True(on.GetProperty("enabled").GetBoolean());
            Assert.Equal("192.0.2.1", on.GetProperty("interfaceAddress").GetString());
            Assert.Equal(["0.0.0.0:67", "192.0.2.1:67"], _network.Bound);
            await AssertSavedAsync("Switch");

            (await PatchAsync(Path, turnOn)).Expect(HttpStatusCode.OK);
            Assert.Equal(2, _network.Bound.Count);

            // An enabled scope may change its range in its subnet, not move to another subnet.
            (await PutAsync(Path, Body("Switch", "192.0.2.30", "192.0.2.45"))).Expect(HttpStatusCode.OK);
            Dictionary<string, object?> moved = Body("Switch", "10.49.0.30", "10.49.0.45");
            AssertConflict(await PutAsync(Path, moved));
            moved["firstAddress"] = "192.0.2.30";
            moved["lastAddress"] = "192.0.2.45";
            moved["subnetMask"] = "255.255.255.128";
            AssertConflict(await PutAsync(Path, moved));

            JsonElement off = (await PatchAsync(Path, new { enabled = false })).Expect(HttpStatusCode.OK).Json;
            Assert.False(off.GetProperty("enabled").GetBoolean());
            Assert.Equal(JsonValueKind.Null, off.GetProperty("interfaceAddress").ValueKind);
            Assert.Empty(_network.Bound);
            await AssertSavedAsync("Switch");

            _network.RefuseBinds = true;
            AssertConflict(await PatchAsync(Path, turnOn), "port-in-use");
            _network.RefuseBinds = false;
            Assert.False((await GetAsync(Path)).Json.GetProperty("enabled").GetBoolean());

            IPAddress otherServer = IPAddress.Parse("192.0.2.254");
            _network.SetInterfaces(
                new InterfaceAddress(DhcpHarness.ServerAddress, 7, AddressAssignment.Dhcp, otherServer)
            );
            AssertConflict(await PatchAsync(Path, turnOn));
            _network.SetInterfaces();
            AssertConflict(await PatchAsync(Path, turnOn));
            Assert.Empty(_network.Bound);
        }
        finally
        {
            _network.RefuseBinds = false;
            _network.SetInterfaces(DhcpWebService.StaticInterface);
            await DeleteAsync(Path);
        }

        Assert.Empty(_network.Bound);
        AssertNotFound(await PatchAsync(Path, turnOn));
    }

    [Fact]
    public async Task AScopeOutsideEveryInterfacesSubnet_ListensForRelaysOnly()
    {
        (await PostAsync("dhcp/scopes", Body("Relayed", "10.50.0.10", "10.50.0.20"))).Expect(HttpStatusCode.Created);

        JsonElement on = (await PatchAsync("dhcp/scopes/Relayed", new { enabled = true }))
            .Expect(HttpStatusCode.OK).Json;
        Assert.Equal("0.0.0.0", on.GetProperty("interfaceAddress").GetString());
        Assert.Equal(["0.0.0.0:67"], _network.Bound);

        V1Reply notBoolean = await PatchAsync("dhcp/scopes/Relayed", new { enabled = "yes" });
        Assert.Equal(["enabled"], ZoneCalls.RefusedFields(notBoolean));

        (await DeleteAsync("dhcp/scopes/Relayed")).Expect(HttpStatusCode.NoContent);
        Assert.Empty(_network.Bound);
    }

    [Fact]
    public async Task Leases_AreListed_Reserved_Released_AndDeclinedAddressesReturned()
    {
        const string Scope = "Leases";
        const string ScopePath = "dhcp/scopes/" + Scope;
        const string ScopeLeases = ScopePath + "/leases";
        const string Declined = ScopePath + "/declined-addresses";
        (await PostAsync("dhcp/scopes", Body(Scope, "192.0.2.10", "192.0.2.20"))).Expect(HttpStatusCode.Created);
        (await PatchAsync(ScopePath, new { enabled = true })).Expect(HttpStatusCode.OK);
        try
        {
            IPAddress address = await LeaseAsync(ClientMac, "laptop");
            await Host.Devices.PollAsync(TestContext.Current.CancellationToken);
            string? deviceId = (await GetAsync("devices")).Json.GetProperty("items")
                .EnumerateArray().Single(static d => d.GetProperty("mac").GetString() == ClientMac)
                .GetProperty("id").GetString();

            JsonElement lease = Assert.Single(await ItemsAsync("dhcp/leases"), static l => ScopeOf(l) == Scope);
            Assert.Equal(
                ["scope", "address", "mac", "hostname", "type", "expiresAt", "deviceId"],
                lease.EnumerateObject().Select(static field => field.Name)
            );
            Assert.Equal(address.ToString(), lease.GetProperty("address").GetString());
            Assert.Equal(ClientMac, lease.GetProperty("mac").GetString());
            Assert.Equal("laptop", lease.GetProperty("hostname").GetString());
            Assert.Equal("dynamic", lease.GetProperty("type").GetString());
            Assert.True(lease.GetProperty("expiresAt").GetDateTime() > DateTime.UtcNow.AddHours(23));
            Assert.Equal(deviceId, lease.GetProperty("deviceId").GetString());
            Assert.Single(await ItemsAsync(ScopeLeases));
            Assert.Equal(1, (await CountsAsync(Scope)).GetProperty("dynamic").GetInt32());

            // Reserving with no address takes the lease's, and the lease becomes reserved in place.
            JsonElement reserved = (await PostAsync(ScopePath + "/reservations", new { mac = ClientMac }))
                .Expect(HttpStatusCode.Created).Json;
            Assert.Equal(address.ToString(), reserved.GetProperty("address").GetString());
            Assert.Equal("reserved", TypeOf(Assert.Single(await ItemsAsync(ScopeLeases))));
            ZoneCalls.AssertJson("""{"dynamic":0,"reserved":1,"excluded":0,"free":10}""", await CountsAsync(Scope));
            await AssertSavedAsync(Scope);

            // Releasing ends the lease and keeps the reservation; the device gets its address back.
            string leasePath = ScopeLeases + "/" + ClientMac;
            (await DeleteAsync(leasePath)).Expect(HttpStatusCode.NoContent);
            Assert.Empty(await ItemsAsync(ScopeLeases));
            AssertNotFound(await DeleteAsync(leasePath));
            Assert.Single(await ItemsAsync(ScopePath + "/reservations"));
            await AssertSavedAsync(Scope);
            Assert.Equal(address, await LeaseAsync(ClientMac, "laptop"));

            // Removing the reservation makes the live lease dynamic.
            (await DeleteAsync(ScopePath + "/reservations/" + ClientMac)).Expect(HttpStatusCode.NoContent);
            Assert.Equal("dynamic", TypeOf(Assert.Single(await ItemsAsync(ScopeLeases))));
            await AssertSavedAsync(Scope);

            // A declined address is held out of the pool until returned.
            Assert.Null(await DhcpHarness.ExchangeAsync(Host.Dhcp, DhcpHarness.Decline(ClientMac, address)));
            Assert.Empty(await ItemsAsync(ScopeLeases));
            JsonElement declined = Assert.Single(await ItemsAsync(Declined));
            Assert.Equal(["address", "returnsAt"], declined.EnumerateObject().Select(static field => field.Name));
            Assert.Equal(address.ToString(), declined.GetProperty("address").GetString());
            Assert.True(declined.GetProperty("returnsAt").GetDateTime() > DateTime.UtcNow.AddHours(23));
            Assert.NotEqual(address, await LeaseAsync(ClientMac, "laptop"));

            string declinedPath = Declined + "/" + address;
            (await DeleteAsync(declinedPath)).Expect(HttpStatusCode.NoContent);
            Assert.Empty(await ItemsAsync(Declined));
            AssertNotFound(await DeleteAsync(declinedPath));
            AssertNotFound(await DeleteAsync(Declined + "/192.0.2"));
            AssertNotFound(await DeleteAsync(ScopeLeases + "/not-a-mac"));
        }
        finally
        {
            await DeleteAsync(ScopePath);
        }

        Assert.DoesNotContain(await ItemsAsync("dhcp/leases"), static l => ScopeOf(l) == Scope);
    }

    [Fact]
    public async Task Reservations_AreAdded_Changed_AndRemoved_WithTheirChecks()
    {
        const string Scope = "Res";
        string reservations = "dhcp/scopes/" + Scope + "/reservations";
        Dictionary<string, object?> body = Body(Scope, "10.51.0.10", "10.51.0.100");
        body["exclusions"] = new[] { new { firstAddress = "10.51.0.90", lastAddress = "10.51.0.100" } };
        (await PostAsync("dhcp/scopes", body)).Expect(HttpStatusCode.Created);

        object printer = new
        {
            mac = "3C:24:F0:00:51:01",
            address = "10.51.0.20",
            hostname = " printer ",
            comment = "Office",
        };
        ZoneCalls.AssertJson(
            """{"mac":"3C:24:F0:00:51:01","address":"10.51.0.20","hostname":"printer","comment":"Office"}""",
            (await PostAsync(reservations, printer)).Expect(HttpStatusCode.Created).Json
        );
        await AssertSavedAsync(Scope);

        const string Second = "3C:24:F0:00:51:02";
        AssertConflict(await PostAsync(reservations, new { mac = "3c-24-f0-00-51-01", address = "10.51.0.21" }));
        AssertConflict(await PostAsync(reservations, new { mac = Second, address = "10.51.0.20" }));
        Assert.Equal(["address"], await RefusedAsync(reservations, new { mac = Second, address = "10.51.0.5" }));
        Assert.Equal(["address"], await RefusedAsync(reservations, new { mac = Second, address = "10.51.0.95" }));
        Assert.Equal(["address"], await RefusedAsync(reservations, new { mac = Second }));
        Assert.Equal(["mac"], await RefusedAsync(reservations, new { address = "10.51.0.22" }));
        Assert.Equal(
            ["comment", "hostname"],
            await RefusedAsync(
                reservations,
                new { mac = Second, address = "10.51.0.22", hostname = new string('h', 256), comment = "a\u0001" }
            )
        );

        JsonElement second = (await PostAsync(reservations, new { mac = "3c-24-f0-00-51-02", address = "10.51.0.21" }))
            .Expect(HttpStatusCode.Created).Json;
        Assert.Equal(Second, second.GetProperty("mac").GetString());
        Assert.Equal(JsonValueKind.Null, second.GetProperty("hostname").ValueKind);
        Assert.Equal(
            ["10.51.0.20", "10.51.0.21"],
            (await ItemsAsync(reservations)).Select(static r => r.GetProperty("address").GetString())
        );

        string first = reservations + "/3C:24:F0:00:51:01";
        object moved = new { address = "10.51.0.22", hostname = (string?)null, comment = (string?)null };
        ZoneCalls.AssertJson(
            """{"mac":"3C:24:F0:00:51:01","address":"10.51.0.22","hostname":null,"comment":null}""",
            (await PutAsync(first, moved)).Expect(HttpStatusCode.OK).Json
        );
        await AssertSavedAsync(Scope);
        AssertConflict(await PutAsync(first, new { address = "10.51.0.21" }));
        Assert.Equal(["address"], ZoneCalls.RefusedFields(await PutAsync(first, new { address = "10.51.0.99" })));
        Assert.Equal(["address"], ZoneCalls.RefusedFields(await PutAsync(first, new { hostname = "x" })));
        AssertNotFound(await PutAsync(reservations + "/3C:24:F0:00:51:09", new { address = "10.51.0.30" }));
        AssertNotFound(await PutAsync(reservations + "/nope", new { address = "10.51.0.30" }));

        (await DeleteAsync(first)).Expect(HttpStatusCode.NoContent);
        AssertNotFound(await DeleteAsync(first));
        Assert.Single(await ItemsAsync(reservations));
        await AssertSavedAsync(Scope);

        AssertNotFound(await PostAsync("dhcp/scopes/Nope/reservations", new { mac = Second, address = "10.51.0.30" }));
    }

    [Fact]
    public async Task AReservation_CanBeMadeFromADevice_ThatHasAMac()
    {
        const string Reservations = "dhcp/scopes/FromDevice/reservations";
        (await PostAsync("dhcp/scopes", Body("FromDevice", "10.52.0.10", "10.52.0.100")))
            .Expect(HttpStatusCode.Created);
        _arp.Set(("10.52.0.30", "3C:24:F0:00:52:01"));
        Host.Devices.ObserveQuery(IPAddress.Parse("10.53.0.5"));
        await Host.Devices.PollAsync(TestContext.Current.CancellationToken);

        JsonElement[] devices = await ItemsAsync("devices");
        string? withMac = devices.Single(static d => d.GetProperty("mac").GetString() == "3C:24:F0:00:52:01")
            .GetProperty("id").GetString();
        string? addressOnly = devices.Single(static d =>
                d.GetProperty("addresses").EnumerateArray().Any(static a => a.GetString() == "10.53.0.5"))
            .GetProperty("id").GetString();

        JsonElement reserved = (await PostAsync(Reservations, new { deviceId = withMac, address = "10.52.0.30" }))
            .Expect(HttpStatusCode.Created).Json;
        Assert.Equal("3C:24:F0:00:52:01", reserved.GetProperty("mac").GetString());

        const string Address = "10.52.0.31";
        Assert.Equal(["deviceId"], await RefusedAsync(Reservations, new { deviceId = addressOnly, address = Address }));
        const string Unknown = "0000000000000000";
        Assert.Equal(["deviceId"], await RefusedAsync(Reservations, new { deviceId = Unknown, address = Address }));
        Assert.Equal(
            ["deviceId"],
            await RefusedAsync(Reservations, new { mac = "3C:24:F0:00:52:02", deviceId = withMac, address = Address })
        );
    }

    [Theory]
    [InlineData("GET", "dhcp/scopes/Missing")]
    [InlineData("GET", "dhcp/scopes/Missing/leases")]
    [InlineData("GET", "dhcp/scopes/Missing/reservations")]
    [InlineData("GET", "dhcp/scopes/Missing/declined-addresses")]
    [InlineData("DELETE", "dhcp/scopes/Missing")]
    [InlineData("DELETE", "dhcp/scopes/Missing/leases/" + ClientMac)]
    [InlineData("DELETE", "dhcp/scopes/Missing/reservations/" + ClientMac)]
    [InlineData("DELETE", "dhcp/scopes/Missing/declined-addresses/10.0.0.1")]
    public async Task AnUnknownScope_IsNotFound(string method, string path)
    {
        AssertNotFound(await AdminAsync(new HttpMethod(method), path));
    }

    [Fact]
    public async Task ASessionWithoutTheDhcpSection_IsForbidden_UntilGranted()
    {
        await EnsureScopeAsync("Restricted", "10.54.0.10", "10.54.0.20");
        string user = await _web.CreateUserAsync("dhcp-viewer");
        string session = await _web.ConsoleSignInAsync(user);
        string admin = await _web.AdminSessionAsync();

        // Upstream's default config lets Everyone view DHCP; take that away first.
        object noGrants = new { users = Array.Empty<object>(), groups = Array.Empty<object>() };
        (await _web.V1Async(HttpMethod.Put, "permissions/dhcp", noGrants, admin)).Expect(HttpStatusCode.OK);

        Task<V1Reply> As(HttpMethod method, string path, object? body = null) =>
            _web.V1Async(method, path, body, session);

        AssertForbidden(await As(HttpMethod.Get, "dhcp/scopes"), "view");
        AssertForbidden(await As(HttpMethod.Get, "dhcp/leases"), "view");
        AssertForbidden(await As(HttpMethod.Get, "dhcp/scopes/Restricted/declined-addresses"), "view");

        object grants = new
        {
            users = new[] { new { username = user, view = true, modify = false, delete = false } },
            groups = Array.Empty<object>(),
        };
        (await _web.V1Async(HttpMethod.Put, "permissions/dhcp", grants, admin)).Expect(HttpStatusCode.OK);

        (await As(HttpMethod.Get, "dhcp/scopes")).Expect(HttpStatusCode.OK);
        (await As(HttpMethod.Get, "dhcp/scopes/Restricted")).Expect(HttpStatusCode.OK);
        (await As(HttpMethod.Get, "dhcp/leases")).Expect(HttpStatusCode.OK);
        AssertForbidden(await As(HttpMethod.Post, "dhcp/scopes", Body("Viewer", "10.55.0.10", "10.55.0.20")), "modify");
        Dictionary<string, object?> replaced = Body("Restricted", "10.54.0.10", "10.54.0.30");
        AssertForbidden(await As(HttpMethod.Put, "dhcp/scopes/Restricted", replaced), "modify");
        AssertForbidden(await As(HttpMethod.Patch, "dhcp/scopes/Restricted", new { enabled = true }), "modify");
        object reservation = new { mac = ClientMac, address = "10.54.0.12" };
        AssertForbidden(await As(HttpMethod.Post, "dhcp/scopes/Restricted/reservations", reservation), "modify");
        AssertForbidden(await As(HttpMethod.Delete, "dhcp/scopes/Restricted"), "delete");
        AssertForbidden(await As(HttpMethod.Delete, "dhcp/scopes/Restricted/leases/" + ClientMac), "delete");
        AssertForbidden(await As(HttpMethod.Delete, "dhcp/scopes/Restricted/reservations/" + ClientMac), "delete");
        AssertForbidden(await As(HttpMethod.Delete, "dhcp/scopes/Restricted/declined-addresses/10.54.0.12"), "delete");
        Assert.True(Host.Dhcp.Scopes.ContainsKey("Restricted"));
        Assert.False(Host.Dhcp.Scopes.ContainsKey("Viewer"));
        Assert.Empty(Host.Dhcp.Scopes["Restricted"].ReservedLeases);
    }

    [Fact]
    public async Task AddingLeaseNamesToAZone_NeedsTheZoneGrantsAPtrRecordNeeds()
    {
        await ZoneCalls.CreatePrimaryAsync(_web, "covered.example");
        string session = await UserSessionAsync("zone-writer", PermissionFlag.ViewModify, PermissionFlag.View);
        User user = ZoneCalls.UserNamed(_web, "zone-writer");
        Task<V1Reply> As(HttpMethod method, string path, object body) => _web.V1Async(method, path, body, session);

        Dictionary<string, object?> body = Body("ZoneNames", "10.57.0.10", "10.57.0.20");
        body["addToZone"] = true;
        body["domainName"] = "lan.covered.example";
        AssertForbiddenZone(await As(HttpMethod.Post, "dhcp/scopes", body), "covered.example");
        body["domainName"] = "uncovered.test";
        AssertForbiddenZone(await As(HttpMethod.Post, "dhcp/scopes", body), null);
        Assert.False(Host.Dhcp.Scopes.ContainsKey("ZoneNames"));

        // zones: modify lets a scope name a domain no zone covers, but not one a zone the user can't write covers.
        _web.AuthManager.SetPermission(PermissionSection.Zones, user, PermissionFlag.ViewModify);
        (await As(HttpMethod.Post, "dhcp/scopes", body)).Expect(HttpStatusCode.Created);
        body["domainName"] = "lan.covered.example";
        AssertForbiddenZone(await As(HttpMethod.Put, "dhcp/scopes/ZoneNames", body), "covered.example");
        Assert.Equal("uncovered.test", await DomainOfAsync("ZoneNames"));

        ZoneCalls.GrantZone(_web, "covered.example", "zone-writer", PermissionFlag.ViewModify);
        (await As(HttpMethod.Put, "dhcp/scopes/ZoneNames", body)).Expect(HttpStatusCode.OK);
        await AssertSavedAsync("ZoneNames");

        // A scope already adding names to a domain keeps doing so without the grants; starting again needs them.
        _web.AuthManager.SetPermission(PermissionSection.Zones, user, PermissionFlag.View);
        ZoneCalls.GrantZone(_web, "covered.example", "zone-writer", PermissionFlag.None);
        body["offerDelayMs"] = 100;
        (await As(HttpMethod.Put, "dhcp/scopes/ZoneNames", body)).Expect(HttpStatusCode.OK);
        body["addToZone"] = false;
        (await As(HttpMethod.Put, "dhcp/scopes/ZoneNames", body)).Expect(HttpStatusCode.OK);
        body["addToZone"] = true;
        AssertForbiddenZone(await As(HttpMethod.Put, "dhcp/scopes/ZoneNames", body), "covered.example");
        Assert.False((await GetAsync("dhcp/scopes/ZoneNames")).Json.GetProperty("addToZone").GetBoolean());
    }

    [Fact]
    public async Task AToken_AddsLeaseNamesToAZone_OnlyWithZonesModifyInItsOwnSet()
    {
        await ZoneCalls.CreatePrimaryAsync(_web, "tokens.example");
        string session =
            await UserSessionAsync("zone-token-maker", PermissionFlag.ViewModify, PermissionFlag.ViewModify);
        ZoneCalls.GrantZone(_web, "tokens.example", "zone-token-maker", PermissionFlag.ViewModify);
        object editor = WebServiceHarness.Flags(true, true);
        (_, string dhcpOnly) = await _web.CreateApiTokenAsync(session, new { dhcp = editor });
        (_, string both) = await _web.CreateApiTokenAsync(session, new { dhcp = editor, zones = editor });

        Dictionary<string, object?> body = Body("TokenNames", "10.58.0.10", "10.58.0.20");
        body["addToZone"] = true;
        body["domainName"] = "lan.tokens.example";
        Task<V1Reply> Post(string token) => _web.V1WithTokenAsync(HttpMethod.Post, "dhcp/scopes", token, body);

        AssertForbiddenZone(await Post(dhcpOnly), "tokens.example");
        body["domainName"] = "uncovered-token.test";
        AssertForbiddenZone(await Post(dhcpOnly), null);
        Assert.False(Host.Dhcp.Scopes.ContainsKey("TokenNames"));

        body["domainName"] = "lan.tokens.example";
        (await Post(both)).Expect(HttpStatusCode.Created);

        // The zone grant a token is checked against is its maker's.
        ZoneCalls.GrantZone(_web, "tokens.example", "zone-token-maker", PermissionFlag.View);
        body["domainName"] = "office.tokens.example";
        AssertForbiddenZone(
            await _web.V1WithTokenAsync(HttpMethod.Put, "dhcp/scopes/TokenNames", both, body),
            "tokens.example"
        );
        Assert.Equal("lan.tokens.example", await DomainOfAsync("TokenNames"));
    }

    /// <summary>
    /// The engine puts each address's PTR record in the zone covering that address's own reverse name, so a zone
    /// above the scope's block and a zone inside it both count; with none, it makes the block's zone.
    /// </summary>
    [Fact]
    public async Task ReverseZonesTheEngineWouldWrite_NeedTheSameGrants()
    {
        await ZoneCalls.CreatePrimaryAsync(_web, "60.10.in-addr.arpa");
        string session = await UserSessionAsync("reverse-writer", PermissionFlag.ViewModify, PermissionFlag.ViewModify);
        Task<V1Reply> As(HttpMethod method, string path, object body) => _web.V1Async(method, path, body, session);

        // The forward domain is one no zone covers, which zones: modify alone allows.
        Dictionary<string, object?> body = Body("ReverseNames", "10.60.0.10", "10.60.0.20");
        body["addToZone"] = true;
        body["domainName"] = "reverse.test";
        AssertForbiddenZone(await As(HttpMethod.Post, "dhcp/scopes", body), "60.10.in-addr.arpa");
        Assert.False(Host.Dhcp.Scopes.ContainsKey("ReverseNames"));

        ZoneCalls.GrantZone(_web, "60.10.in-addr.arpa", "reverse-writer", PermissionFlag.ViewModify);
        (await As(HttpMethod.Post, "dhcp/scopes", body)).Expect(HttpStatusCode.Created);

        // A zone for one address inside the range takes that address's PTR record.
        await ZoneCalls.CreatePrimaryAsync(_web, "25.0.60.10.in-addr.arpa");
        body["lastAddress"] = "10.60.0.30";
        AssertForbiddenZone(await As(HttpMethod.Put, "dhcp/scopes/ReverseNames", body), "25.0.60.10.in-addr.arpa");
        Assert.Equal("10.60.0.20", await FieldOfAsync("ReverseNames", "lastAddress"));
        ZoneCalls.GrantZone(_web, "25.0.60.10.in-addr.arpa", "reverse-writer", PermissionFlag.ViewModify);
        (await As(HttpMethod.Put, "dhcp/scopes/ReverseNames", body)).Expect(HttpStatusCode.OK);

        // Without zones: modify, the engine can't be left to make a reverse zone.
        User writer = ZoneCalls.UserNamed(_web, "reverse-writer");
        _web.AuthManager.SetPermission(PermissionSection.Zones, writer, PermissionFlag.View);
        body["offerDelayMs"] = 100;
        (await As(HttpMethod.Put, "dhcp/scopes/ReverseNames", body)).Expect(HttpStatusCode.OK);
        body["lastAddress"] = "10.60.0.40";
        AssertForbiddenZone(await As(HttpMethod.Put, "dhcp/scopes/ReverseNames", body), "60.10.in-addr.arpa");
        await AssertSavedAsync("ReverseNames");
    }

    /// <summary>
    /// A /20 scope's addresses get the zones of their own /24s, so a zone for one /24 in the range counts, and a
    /// /24 no zone covers would be made.
    /// </summary>
    [Fact]
    public async Task AWideScope_NeedsTheGrantOfEachReverseZoneInItsRange()
    {
        await ZoneCalls.CreatePrimaryAsync(_web, "17.61.10.in-addr.arpa");
        string session = await UserSessionAsync("wide-writer", PermissionFlag.ViewModify, PermissionFlag.ViewModify);
        Dictionary<string, object?> body = Body("Wide", "10.61.16.10", "10.61.17.20");
        body["subnetMask"] = "255.255.240.0";
        body["addToZone"] = true;
        body["domainName"] = "wide.test";

        AssertForbiddenZone(await _web.V1Async(HttpMethod.Post, "dhcp/scopes", body, session), "17.61.10.in-addr.arpa");
        ZoneCalls.GrantZone(_web, "17.61.10.in-addr.arpa", "wide-writer", PermissionFlag.ViewModify);
        (await _web.V1Async(HttpMethod.Post, "dhcp/scopes", body, session)).Expect(HttpStatusCode.Created);
        await AssertSavedAsync("Wide");

        // The engine agrees: a named reservation in each /24 writes into the existing zone and makes the other.
        object first = new { mac = "3C:24:F0:00:61:01", address = "10.61.16.30", hostname = "one" };
        object second = new { mac = "3C:24:F0:00:61:02", address = "10.61.17.15", hostname = "two" };
        (await PostAsync("dhcp/scopes/Wide/reservations", first)).Expect(HttpStatusCode.Created);
        (await PostAsync("dhcp/scopes/Wide/reservations", second)).Expect(HttpStatusCode.Created);
        AuthZoneManager zones = _web.DnsServer.AuthZoneManager;
        Assert.NotNull(zones.GetAuthZoneInfo("16.61.10.in-addr.arpa"));
        Assert.Single(zones.GetRecords("16.61.10.in-addr.arpa", "30.16.61.10.in-addr.arpa", DnsResourceRecordType.PTR));
        Assert.Single(zones.GetRecords("17.61.10.in-addr.arpa", "15.17.61.10.in-addr.arpa", DnsResourceRecordType.PTR));
    }

    [Fact]
    public async Task AToken_WritesReverseZones_OnlyWithZonesModifyInItsOwnSet_AndItsMakersGrant()
    {
        await ZoneCalls.CreatePrimaryAsync(_web, "62.10.in-addr.arpa");
        Dictionary<string, object?> body = Body("TokenReverse", "10.62.0.10", "10.62.0.20");
        body["addToZone"] = true;
        body["domainName"] = "token-reverse.test";
        (await PostAsync("dhcp/scopes", body)).Expect(HttpStatusCode.Created);

        string session =
            await UserSessionAsync("reverse-token-maker", PermissionFlag.ViewModify, PermissionFlag.ViewModify);
        ZoneCalls.GrantZone(_web, "62.10.in-addr.arpa", "reverse-token-maker", PermissionFlag.ViewModify);
        object editor = WebServiceHarness.Flags(true, true);
        (_, string dhcpOnly) = await _web.CreateApiTokenAsync(session, new { dhcp = editor });
        (_, string both) = await _web.CreateApiTokenAsync(session, new { dhcp = editor, zones = editor });
        Task<V1Reply> Put(string token) =>
            _web.V1WithTokenAsync(HttpMethod.Put, "dhcp/scopes/TokenReverse", token, body);

        // Only the range changes, so only the reverse zone is checked.
        body["lastAddress"] = "10.62.0.30";
        AssertForbiddenZone(await Put(dhcpOnly), "62.10.in-addr.arpa");
        (await Put(both)).Expect(HttpStatusCode.OK);

        ZoneCalls.GrantZone(_web, "62.10.in-addr.arpa", "reverse-token-maker", PermissionFlag.View);
        body["lastAddress"] = "10.62.0.40";
        AssertForbiddenZone(await Put(both), "62.10.in-addr.arpa");
        Assert.Equal("10.62.0.30", await FieldOfAsync("TokenReverse", "lastAddress"));
    }

    [Fact]
    public async Task AReplaceThatDropsAReservation_NeedsDhcpDelete()
    {
        const string Path = "dhcp/scopes/Drops";
        Dictionary<string, object?> both = Body("Drops", "10.59.0.10", "10.59.0.20");
        both["reservations"] = new[]
        {
            Reservation("3C:24:F0:00:59:01", "10.59.0.12"),
            Reservation("3C:24:F0:00:59:02", "10.59.0.13"),
        };
        Dictionary<string, object?> moved = Body("Drops", "10.59.0.10", "10.59.0.20");
        moved["reservations"] = new[]
        {
            Reservation("3C:24:F0:00:59:01", "10.59.0.14"),
            Reservation("3C:24:F0:00:59:02", "10.59.0.13"),
        };
        Dictionary<string, object?> dropped = Body("Drops", "10.59.0.10", "10.59.0.20");
        dropped["reservations"] = new[] { Reservation("3C:24:F0:00:59:01", "10.59.0.12") };
        (await PostAsync("dhcp/scopes", both)).Expect(HttpStatusCode.Created);

        string editor = await UserSessionAsync("reservation-editor", PermissionFlag.ViewModify, PermissionFlag.View);
        AssertForbidden(await _web.V1Async(HttpMethod.Put, Path, dropped, editor), "delete");
        Assert.Equal(2, (await ItemsAsync(Path + "/reservations")).Length);
        (await _web.V1Async(HttpMethod.Put, Path, moved, editor)).Expect(HttpStatusCode.OK);
        await AssertSavedAsync("Drops");

        // The user holds delete, but a token without it in its set can't drop a reservation.
        string remover =
            await UserSessionAsync("reservation-remover", PermissionFlag.ViewModifyDelete, PermissionFlag.View);
        (_, string modifyOnly) =
            await _web.CreateApiTokenAsync(remover, new { dhcp = WebServiceHarness.Flags(true, true) });
        (_, string withDelete) = await _web.CreateApiTokenAsync(
            remover,
            new { dhcp = WebServiceHarness.Flags(true, true, true) }
        );
        AssertForbidden(await _web.V1WithTokenAsync(HttpMethod.Put, Path, modifyOnly, dropped), "delete");
        Assert.Equal(2, (await ItemsAsync(Path + "/reservations")).Length);
        (await _web.V1WithTokenAsync(HttpMethod.Put, Path, withDelete, dropped)).Expect(HttpStatusCode.OK);
        Assert.Single(await ItemsAsync(Path + "/reservations"));

        (await _web.V1Async(HttpMethod.Put, Path, both, editor)).Expect(HttpStatusCode.OK);
        (await _web.V1Async(HttpMethod.Put, Path, dropped, remover)).Expect(HttpStatusCode.OK);
        await AssertSavedAsync("Drops");
    }

    [Fact]
    public async Task AToken_HoldsOnlyTheDhcpFlagsItWasGiven()
    {
        await EnsureScopeAsync("Tokens", "10.56.0.10", "10.56.0.20");
        string admin = await _web.AdminSessionAsync();
        const string Reservations = "dhcp/scopes/Tokens/reservations";
        const string OneReservation = Reservations + "/" + ClientMac;
        object added = new { mac = ClientMac, address = "10.56.0.12" };
        (_, string none) = await _web.CreateApiTokenAsync(admin, new { devices = WebServiceHarness.Flags(true) });
        (_, string viewer) = await _web.CreateApiTokenAsync(admin, new { dhcp = WebServiceHarness.Flags(true) });
        (_, string editor) = await _web.CreateApiTokenAsync(admin, new { dhcp = WebServiceHarness.Flags(true, true) });
        (_, string remover) = await _web.CreateApiTokenAsync(
            admin,
            new { dhcp = WebServiceHarness.Flags(true, true, true) }
        );

        AssertForbidden(await _web.V1WithTokenAsync(HttpMethod.Get, "dhcp/scopes", none), "view");
        (await _web.V1WithTokenAsync(HttpMethod.Get, "dhcp/scopes/Tokens", viewer)).Expect(HttpStatusCode.OK);
        AssertForbidden(await _web.V1WithTokenAsync(HttpMethod.Post, Reservations, viewer, added), "modify");

        (await _web.V1WithTokenAsync(HttpMethod.Post, Reservations, editor, added)).Expect(HttpStatusCode.Created);
        (await _web.V1WithTokenAsync(HttpMethod.Put, OneReservation, editor, new { address = "10.56.0.13" }))
            .Expect(HttpStatusCode.OK);
        AssertForbidden(await _web.V1WithTokenAsync(HttpMethod.Delete, OneReservation, editor), "delete");
        AssertForbidden(await _web.V1WithTokenAsync(HttpMethod.Delete, "dhcp/scopes/Tokens", editor), "delete");

        (await _web.V1WithTokenAsync(HttpMethod.Delete, OneReservation, remover)).Expect(HttpStatusCode.NoContent);
        (await _web.V1WithTokenAsync(HttpMethod.Delete, "dhcp/scopes/Tokens", remover))
            .Expect(HttpStatusCode.NoContent);
    }

    /// <summary>
    /// Asserts porter.db's rows for the scope load, as the server loads them at start, to the scope the API describes.
    /// Where the scope listens isn't stored.
    /// </summary>
    private async Task AssertSavedAsync(string name)
    {
        JsonObject served = JsonNode.Parse((await AdminAsync(HttpMethod.Get, "dhcp/scopes/" + name))
            .Expect(HttpStatusCode.OK).Json.GetRawText())?.AsObject() ?? throw new InvalidOperationException();

        StoredScope? stored = await ScopeStore.ReadAsync(Host.ConfigFolder, name);
        Assert.NotNull(stored);

        DhcpScopeResponse loaded;
        using (Scope scope = new(stored, Host.Log, Host.Dhcp))
            loaded = DhcpScopes.Describe(scope);

        JsonObject saved = JsonSerializer.SerializeToNode(loaded, ApiJson.Options)?.AsObject()
            ?? throw new InvalidOperationException();
        served["interfaceAddress"] = null;
        saved["interfaceAddress"] = null;
        Assert.Equal(served.ToJsonString(), saved.ToJsonString());
    }

    private async Task EnsureScopeAsync(string name, string first, string last)
    {
        if (!Host.Dhcp.Scopes.ContainsKey(name))
            (await AdminAsync(HttpMethod.Post, "dhcp/scopes", Body(name, first, last))).Expect(HttpStatusCode.Created);
    }

    private async Task<IPAddress> LeaseAsync(string mac, string hostName) =>
        await DhcpHarness.LeaseAsync(Host.Dhcp, mac, hostName) ?? throw new InvalidOperationException("No lease.");

    /// <summary>The items of a list the admin reads, which must succeed.</summary>
    private async Task<JsonElement[]> ItemsAsync(string path) =>
        [.. (await GetAsync(path)).Expect(HttpStatusCode.OK).Json.GetProperty("items").EnumerateArray()];

    private async Task<JsonElement> CountsAsync(string scope) =>
        (await ItemsAsync("dhcp/scopes")).Single(item => item.GetProperty("name").GetString() == scope)
            .GetProperty("counts");

    private async Task<string[]> RefusedAsync(string path, object body) =>
        ZoneCalls.RefusedFields(await PostAsync(path, body));

    private static string? ScopeOf(JsonElement lease) => lease.GetProperty("scope").GetString();

    private static string? TypeOf(JsonElement lease) => lease.GetProperty("type").GetString();

    private async Task<V1Reply> AdminAsync(HttpMethod method, string path, object? body = null) =>
        await ZoneCalls.AsAdminAsync(_web, method, path, body);

    private static StringContent Json(JsonObject body) =>
        new(body.ToJsonString(), Encoding.UTF8, "application/json");

    private static object Reservation(string mac, string address, string? hostname = null, string? comment = null) =>
        new { mac, address, hostname, comment };

    private static string Serialize(object value) => JsonSerializer.Serialize(value, JsonSerializerOptions.Web);

    private static string Ranges(params (string First, string Last)[] ranges) =>
        Serialize(ranges.Select(static range => new { firstAddress = range.First, lastAddress = range.Last }));

    private static string Reservations(params (string Mac, string Address)[] reservations) =>
        Serialize(reservations.Select(static reservation => Reservation(reservation.Mac, reservation.Address)));

    /// <summary>One reservation inside the theory scope's range, with this host name and comment.</summary>
    private static string ReservationWith(string? hostname = null, string? comment = null) =>
        Serialize(new[] { Reservation("3C:24:F0:00:43:01", "10.43.0.15", hostname, comment) });

    private static string Route(string destination, string? router) => Serialize(new[] { new { destination, router } });

    private static string VendorInfo(params (string Identifier, string Information)[] entries) =>
        Serialize(entries.Select(static entry =>
            new { identifier = entry.Identifier, information = entry.Information }));

    private Task<V1Reply> GetAsync(string path) => AdminAsync(HttpMethod.Get, path);

    private Task<V1Reply> PostAsync(string path, object body) => AdminAsync(HttpMethod.Post, path, body);

    private Task<V1Reply> PutAsync(string path, object body) => AdminAsync(HttpMethod.Put, path, body);

    private Task<V1Reply> PatchAsync(string path, object body) => AdminAsync(HttpMethod.Patch, path, body);

    private Task<V1Reply> DeleteAsync(string path) => AdminAsync(HttpMethod.Delete, path);

    private static void AssertNotFound(V1Reply reply) => reply.Expect(HttpStatusCode.NotFound, "not-found");

    private static void AssertConflict(V1Reply reply, string code = "conflict") =>
        reply.Expect(HttpStatusCode.Conflict, code);

    private static JsonObject BodyJson(string name, string first, string last) =>
        JsonSerializer.SerializeToNode(Body(name, first, last), JsonSerializerOptions.Web)?.AsObject()
        ?? throw new InvalidOperationException();

    /// <summary>A scope body with every field, empty where it can be.</summary>
    private static Dictionary<string, object?> Body(string name, string first, string last) =>
        new()
        {
            ["name"] = name,
            ["firstAddress"] = first,
            ["lastAddress"] = last,
            ["subnetMask"] = "255.255.255.0",
            ["router"] = null,
            ["exclusions"] = Array.Empty<object>(),
            ["leaseSeconds"] = 86400,
            ["offerDelayMs"] = 0,
            ["pingCheck"] = new { enabled = false, timeoutMs = 1000, retries = 2 },
            ["useThisServer"] = false,
            ["dnsServers"] = Array.Empty<string>(),
            ["domainName"] = null,
            ["searchDomains"] = Array.Empty<string>(),
            ["ntpServers"] = Array.Empty<string>(),
            ["ntpServerNames"] = Array.Empty<string>(),
            ["addToZone"] = false,
            ["addToZoneTtl"] = 900,
            ["addToZoneOverwrite"] = false,
            ["reservedOnly"] = false,
            ["reservations"] = Array.Empty<object>(),
            ["staticRoutes"] = Array.Empty<object>(),
            ["bootServerAddress"] = null,
            ["bootServerName"] = null,
            ["bootFile"] = null,
            ["tftpServers"] = Array.Empty<string>(),
            ["winsServers"] = Array.Empty<string>(),
            ["capwapControllers"] = Array.Empty<string>(),
            ["vendorInfo"] = Array.Empty<object>(),
            ["customOptions"] = Array.Empty<object>(),
            ["blockLocallyAdministeredMacs"] = false,
            ["ignoreClientIdentifier"] = true,
        };

    /// <summary>A scope body with every field set, as the API writes it back.</summary>
    private static Dictionary<string, object?> FullBody()
    {
        Dictionary<string, object?> body = Body("Full", "10.40.0.10", "10.40.0.200");
        body["router"] = "10.40.0.1";
        body["exclusions"] = new[] { new { firstAddress = "10.40.0.10", lastAddress = "10.40.0.19" } };
        body["leaseSeconds"] = 45000;
        body["offerDelayMs"] = 250;
        body["pingCheck"] = new { enabled = true, timeoutMs = 500, retries = 3 };
        body["dnsServers"] = new[] { "10.40.0.2", "10.40.0.3" };
        body["domainName"] = "full.example";
        body["searchDomains"] = new[] { "full.example", "example" };
        body["ntpServers"] = new[] { "10.40.0.2" };
        body["ntpServerNames"] = new[] { "time.example" };
        body["addToZone"] = true;
        body["addToZoneTtl"] = 600;
        body["addToZoneOverwrite"] = true;
        body["reservedOnly"] = true;
        body["reservations"] = new[]
        {
            Reservation("3C:24:F0:00:40:01", "10.40.0.50", "printer", "Office"),
            Reservation("3C:24:F0:00:40:02", "10.40.0.60"),
        };
        body["staticRoutes"] = new[] { new { destination = "172.16.0.0/12", router = "10.40.0.1" } };
        body["bootServerAddress"] = "10.40.0.5";
        body["bootServerName"] = "boot";
        body["bootFile"] = "pxelinux.0";
        body["tftpServers"] = new[] { "10.40.0.5" };
        body["winsServers"] = new[] { "10.40.0.6" };
        body["capwapControllers"] = new[] { "10.40.0.7" };
        body["vendorInfo"] = new[] { new { identifier = "MSFT 5.0", information = "0102AB" } };
        body["customOptions"] = new[] { new { code = 252, value = "68747470" } };
        body["blockLocallyAdministeredMacs"] = true;
        body["ignoreClientIdentifier"] = false;
        return body;
    }

    private static void AssertForbidden(V1Reply reply, string flag)
    {
        reply.Expect(HttpStatusCode.Forbidden, "forbidden");
        JsonElement required = reply.Json.GetProperty("required");
        Assert.Equal("dhcp", required.GetProperty("section").GetString());
        Assert.Equal(flag, required.GetProperty("flag").GetString());
    }

    /// <summary>Asserts a 403 for zones: modify on the zone, or on the section (null) for a zone to make.</summary>
    private static void AssertForbiddenZone(V1Reply reply, string? zone) =>
        ZoneCalls.AssertForbidden(reply, "modify", zone);

    private Task<string?> DomainOfAsync(string scope) => FieldOfAsync(scope, "domainName");

    private async Task<string?> FieldOfAsync(string scope, string field) =>
        (await GetAsync("dhcp/scopes/" + scope)).Expect(HttpStatusCode.OK).Json.GetProperty(field).GetString();

    /// <summary>A local user signed in to the console, holding these flags on the dhcp and zones sections.</summary>
    private async Task<string> UserSessionAsync(string username, PermissionFlag dhcp, PermissionFlag zones)
    {
        await _web.CreateUserAsync(username);
        User user = ZoneCalls.UserNamed(_web, username);
        _web.AuthManager.SetPermission(PermissionSection.DhcpServer, user, dhcp);
        _web.AuthManager.SetPermission(PermissionSection.Zones, user, zones);
        return await _web.ConsoleSignInAsync(username);
    }
}
