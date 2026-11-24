using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using DnsServerCore.Api;
using DnsServerCore.Tests.Auth;
using DnsServerCore.Tests.Devices;
using Xunit;

namespace DnsServerCore.Tests.Api;

/// <summary>A running web service whose device registry reads an ARP table the tests fill in.</summary>
public sealed class DeviceWebService : IAsyncLifetime
{
    private WebServiceHarness? _harness;

    internal FakeArpSource Arp { get; } = new();

    internal WebServiceHarness Harness => _harness ?? throw new InvalidOperationException("Not initialized.");

    public async ValueTask InitializeAsync()
    {
        _harness = await WebServiceHarness.StartAsync(arp: Arp);
    }

    public async ValueTask DisposeAsync()
    {
        if (_harness is not null)
            await _harness.DisposeAsync();
    }
}

/// <summary>
/// /api/v1/devices and /api/v1/vendor-registry: the device list with vendors from the bundled registry, renaming,
/// and the devices section's permissions for a console session and a pt_ token.
/// </summary>
public sealed class DeviceApiTests : IClassFixture<DeviceWebService>
{
    private const string ThreeComMac = "02:60:8C:12:34:56";
    private const string RandomMac = "1E:2A:3B:00:00:01";
    private const string GoogleCidMac = "DA:A1:19:00:00:01";
    private const string SmallBlockMac = "70:B3:D5:06:0F:01";

    private readonly WebServiceHarness _web;
    private readonly FakeArpSource _arp;

    public DeviceApiTests(DeviceWebService running)
    {
        _web = running.Harness;
        _arp = running.Arp;
    }

    private IApiHost Host => _web.WebService;

    [Fact]
    public async Task TheList_HasEveryField_WithVendorAndRandomizedMac()
    {
        await SeeAsync(
            ("192.168.1.20", ThreeComMac),
            ("192.168.1.21", RandomMac),
            ("192.168.1.22", SmallBlockMac),
            ("192.168.1.23", GoogleCidMac)
        );

        JsonElement[] items = await ListAsync(await _web.AdminSessionAsync());

        JsonElement threeCom = ByMac(items, ThreeComMac);
        Assert.Equal(
            [
                "id", "name", "nameSource", "mac", "randomizedMac", "vendor", "addresses", "groupId", "lastSeenAt",
                "online", "lease", "pausedUntil", "queriesToday", "blockedToday",
            ],
            threeCom.EnumerateObject().Select(static field => field.Name)
        );
        JsonElement vendor = threeCom.GetProperty("vendor");
        Assert.Equal("3COM", vendor.GetProperty("name").GetString());
        Assert.Equal("maL", vendor.GetProperty("block").GetString());
        Assert.Equal(24, vendor.GetProperty("prefixBits").GetInt32());
        Assert.False(threeCom.GetProperty("randomizedMac").GetBoolean());
        Assert.Equal(
            ["192.168.1.20"],
            threeCom.GetProperty("addresses").EnumerateArray().Select(static a => a.GetString())
        );
        Assert.True(threeCom.GetProperty("online").GetBoolean());
        Assert.Equal(JsonValueKind.Null, threeCom.GetProperty("lease").ValueKind);
        Assert.Equal(JsonValueKind.Null, threeCom.GetProperty("queriesToday").ValueKind);
        Assert.Equal(JsonValueKind.Null, threeCom.GetProperty("blockedToday").ValueKind);
        Assert.DoesNotContain("02608c", Id(threeCom), StringComparison.OrdinalIgnoreCase);

        JsonElement random = ByMac(items, RandomMac);
        Assert.True(random.GetProperty("randomizedMac").GetBoolean());
        Assert.Equal(JsonValueKind.Null, random.GetProperty("vendor").ValueKind);

        JsonElement small = ByMac(items, SmallBlockMac);
        Assert.Equal("maS", small.GetProperty("vendor").GetProperty("block").GetString());
        Assert.Equal(36, small.GetProperty("vendor").GetProperty("prefixBits").GetInt32());

        // The local bit is set, but a CID holder made the address, so it isn't random.
        JsonElement cid = ByMac(items, GoogleCidMac);
        Assert.False(cid.GetProperty("randomizedMac").GetBoolean());
        Assert.Equal("cid", cid.GetProperty("vendor").GetProperty("block").GetString());
        Assert.Equal("Google, Inc.", cid.GetProperty("vendor").GetProperty("name").GetString());
    }

    [Fact]
    public async Task OneDevice_ReadsByItsId_AndAnUnknownIdIsNotFound()
    {
        await SeeAsync(("192.168.1.30", "3C:24:F0:00:00:30"));
        string session = await _web.AdminSessionAsync();
        string id = Id(ByMac(await ListAsync(session), "3C:24:F0:00:00:30"));

        V1Reply reply = (await GetAsync("devices/" + id, session)).Expect(HttpStatusCode.OK);
        Assert.Equal("3C:24:F0:00:00:30", reply.Json.GetProperty("mac").GetString());

        (await GetAsync("devices/3C24F0000030", session)).Expect(HttpStatusCode.NotFound, "not-found");
        (await PatchAsync("devices/nope", new { name = "x" }, session)).Expect(HttpStatusCode.NotFound, "not-found");
    }

    [Fact]
    public async Task Since_FiltersByLastSeen_AndMustBeATime()
    {
        await SeeAsync(("192.168.1.40", "3C:24:F0:00:00:40"));
        string session = await _web.AdminSessionAsync();

        string future = Uri.EscapeDataString(DateTime.UtcNow.AddHours(1).ToString("O"));
        Assert.Empty(
            (await GetAsync("devices?since=" + future, session)).Expect(HttpStatusCode.OK)
                .Json.GetProperty("items").EnumerateArray()
        );

        string past = Uri.EscapeDataString(DateTime.UtcNow.AddHours(-1).ToString("O"));
        Assert.Contains(
            (await GetAsync("devices?since=" + past, session)).Json.GetProperty("items").EnumerateArray(),
            static d => d.GetProperty("mac").GetString() == "3C:24:F0:00:00:40"
        );

        (await GetAsync("devices?since=yesterday", session)).Expect(HttpStatusCode.BadRequest, "bad-request");
    }

    [Fact]
    public async Task Renaming_SetsAConsoleName_AndNullGoesBackToTheAutomaticOne()
    {
        await SeeAsync(("192.168.1.50", "3C:24:F0:00:00:50"));
        string session = await _web.AdminSessionAsync();
        string path = "devices/" + Id(ByMac(await ListAsync(session), "3C:24:F0:00:00:50"));

        JsonElement renamed = (await PatchAsync(path, new { name = "  Kitchen iPad " }, session))
            .Expect(HttpStatusCode.OK).Json;
        Assert.Equal("Kitchen iPad", renamed.GetProperty("name").GetString());
        Assert.Equal("console", renamed.GetProperty("nameSource").GetString());

        JsonElement unchanged = (await PatchAsync(path, new { }, session)).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("Kitchen iPad", unchanged.GetProperty("name").GetString());

        JsonElement reverted = (await PatchAsync(path, new { name = (string?)null }, session))
            .Expect(HttpStatusCode.OK).Json;
        Assert.NotEqual("console", reverted.GetProperty("nameSource").GetString());
        Assert.NotEqual("Kitchen iPad", reverted.GetProperty("name").GetString());
    }

    public static TheoryData<string, string, string> BadPatches =>
        new()
        {
            { "{\"name\":\"\"}", "name", "Enter a name" },
            { "{\"name\":\"   \"}", "name", "Enter a name" },
            { "{\"name\":\"" + new string('x', 101) + "\"}", "name", "at most 100" },
            { "{\"name\":\"tab\\there\"}", "name", "control characters" },
            { "{\"name\":42}", "name", "Must be a string." },
            { "{\"name\":[\"a\"]}", "name", "Must be a string." },
            { "{\"groupId\":\"g1\"}", "groupId", "Must be" },
            { "{\"groupId\":999999}", "groupId", "No group has this ID." },
        };

    /// <summary>
    /// A device moves to a blocking group and back to Everyone, and its own pause starts and ends, each shown on the
    /// device.
    /// </summary>
    [Fact]
    public async Task ADevice_MovesBetweenBlockingGroups_AndPausesOnItsOwn()
    {
        await SeeAsync(("192.168.1.90", "3C:24:F0:00:00:90"));
        string session = await _web.AdminSessionAsync();
        JsonElement device = ByMac(await ListAsync(session), "3C:24:F0:00:00:90");
        string path = "devices/" + Id(device);
        long everyone = device.GetProperty("groupId").GetInt64();
        Assert.Equal(JsonValueKind.Null, device.GetProperty("pausedUntil").ValueKind);

        long kids = (await _web.V1Async(HttpMethod.Post, "blocking/groups", new { name = "Device Kids" }, session))
            .Expect(HttpStatusCode.Created).Json.GetProperty("id").GetInt64();

        JsonElement moved = (await PatchAsync(path, new { groupId = kids }, session)).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(kids, moved.GetProperty("groupId").GetInt64());
        JsonElement group = (await GetAsync("blocking/groups", session)).Json.GetProperty("items")
            .EnumerateArray().Single(g => g.GetProperty("id").GetInt64() == kids);
        Assert.Equal(1, group.GetProperty("deviceCount").GetInt32());

        JsonElement back = (await PatchAsync(path, new { groupId = everyone }, session)).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(everyone, back.GetProperty("groupId").GetInt64());

        JsonElement paused = (await _web.V1Async(HttpMethod.Put, path + "/pause", new { minutes = 30 }, session))
            .Expect(HttpStatusCode.OK).Json;
        Assert.True(paused.GetProperty("pausedUntil").GetDateTime() > DateTime.UtcNow.AddMinutes(29));
        JsonElement pause = (await GetAsync("blocking/pause", session)).Json;
        Assert.Contains(
            pause.GetProperty("devices").EnumerateArray(),
            d => d.GetProperty("deviceId").GetString() == Id(device)
        );

        JsonElement resumed = (await _web.V1Async(HttpMethod.Delete, path + "/pause", session: session))
            .Expect(HttpStatusCode.OK).Json;
        Assert.Equal(JsonValueKind.Null, resumed.GetProperty("pausedUntil").ValueKind);

        (await _web.V1Async(HttpMethod.Put, path + "/pause", new { minutes = 0 }, session))
            .Expect(HttpStatusCode.UnprocessableEntity, "validation-failed");
        (await _web.V1Async(HttpMethod.Put, "devices/nobody/pause", new { minutes = 5 }, session))
            .Expect(HttpStatusCode.NotFound);
    }

    /// <summary>The devices section alone doesn't move a device between groups or pause it. Those ask blocking.
    /// </summary>
    [Fact]
    public async Task ADevicesGroupAndPause_AskForBlockingModify()
    {
        await SeeAsync(("192.168.1.91", "3C:24:F0:00:00:91"));
        string admin = await _web.AdminSessionAsync();
        string path = "devices/" + Id(ByMac(await ListAsync(admin), "3C:24:F0:00:00:91"));

        string username = await _web.CreateUserAsync("device-renamer");
        object devicesOnly = new
        {
            users = new[] { new { username, view = true, modify = true, delete = false } },
            groups = Array.Empty<object>(),
        };
        (await _web.V1Async(HttpMethod.Put, "permissions/devices", devicesOnly, admin)).Expect(HttpStatusCode.OK);
        object noBlocking = new { users = Array.Empty<object>(), groups = Array.Empty<object>() };
        (await _web.V1Async(HttpMethod.Put, "permissions/blocking", noBlocking, admin)).Expect(HttpStatusCode.OK);

        string session = await _web.ConsoleSignInAsync(username);
        (await PatchAsync(path, new { name = "Renamed" }, session)).Expect(HttpStatusCode.OK);
        (await PatchAsync(path, new { groupId = 1 }, session)).Expect(HttpStatusCode.Forbidden, "forbidden");
        (await _web.V1Async(HttpMethod.Put, path + "/pause", new { minutes = 5 }, session))
            .Expect(HttpStatusCode.Forbidden, "forbidden");
    }

    [Theory]
    [MemberData(nameof(BadPatches))]
    public async Task ABadPatch_IsRefusedNamingTheField(string body, string field, string message)
    {
        await SeeAsync(("192.168.1.60", "3C:24:F0:00:00:60"));
        string session = await _web.AdminSessionAsync();
        string path = "devices/" + Id(ByMac(await ListAsync(session), "3C:24:F0:00:00:60"));

        V1Reply reply = await PatchAsync(path, new StringContent(body, Encoding.UTF8, "application/json"), session);

        reply.Expect(HttpStatusCode.UnprocessableEntity, "validation-failed");
        string? error = reply.Json.GetProperty("errors").GetProperty(field)[0].GetString();
        Assert.Contains(message, error, StringComparison.Ordinal);
        Assert.NotEqual("console", (await GetAsync(path, session)).Json.GetProperty("nameSource").GetString());
    }

    [Fact]
    public async Task ASessionWithoutTheDevicesSection_IsForbidden_UntilGranted()
    {
        await SeeAsync(("192.168.1.70", "3C:24:F0:00:00:70"));
        string user = await _web.CreateUserAsync("device-viewer");
        string session = await _web.ConsoleSignInAsync(user);
        string admin = await _web.AdminSessionAsync();
        string path = "devices/" + Id(ByMac(await ListAsync(admin), "3C:24:F0:00:00:70"));

        AssertForbidden(await GetAsync("devices", session), "view");
        AssertForbidden(await GetAsync(path, session), "view");
        AssertForbidden(await GetAsync("vendor-registry", session), "view");
        JsonElement me = (await GetAsync("me", session)).Json;
        Assert.False(me.GetProperty("permissions").GetProperty("devices").GetProperty("view").GetBoolean());

        object grants = new
        {
            users = new[] { new { username = user, view = true, modify = false, delete = false } },
            groups = Array.Empty<object>(),
        };
        (await _web.V1Async(HttpMethod.Put, "permissions/devices", grants, admin)).Expect(HttpStatusCode.OK);

        (await GetAsync("devices", session)).Expect(HttpStatusCode.OK);
        (await GetAsync("vendor-registry", session)).Expect(HttpStatusCode.OK);
        AssertForbidden(await PatchAsync(path, new { name = "x" }, session), "modify");
        AssertForbidden(await PatchAsync("vendor-registry", new { refreshIntervalDays = 7 }, session), "modify");
        AssertForbidden(await _web.V1Async(HttpMethod.Post, "vendor-registry/refresh", session: session), "modify");
    }

    [Fact]
    public async Task AToken_HoldsOnlyTheDevicesFlagsItWasGiven()
    {
        await SeeAsync(("192.168.1.80", "3C:24:F0:00:00:80"));
        string admin = await _web.AdminSessionAsync();
        string path = "devices/" + Id(ByMac(await ListAsync(admin), "3C:24:F0:00:00:80"));
        (_, string none) = await _web.CreateApiTokenAsync(admin, new { zones = WebServiceHarness.Flags(true) });
        (_, string viewer) = await _web.CreateApiTokenAsync(admin, new { devices = WebServiceHarness.Flags(true) });
        (_, string editor) = await _web.CreateApiTokenAsync(
            admin,
            new { devices = WebServiceHarness.Flags(true, true) }
        );

        AssertForbidden(await _web.V1WithTokenAsync(HttpMethod.Get, "devices", none), "view");
        (await _web.V1WithTokenAsync(HttpMethod.Get, "devices", viewer)).Expect(HttpStatusCode.OK);
        (await _web.V1WithTokenAsync(HttpMethod.Get, path, viewer)).Expect(HttpStatusCode.OK);
        AssertForbidden(await _web.V1WithTokenAsync(HttpMethod.Patch, path, viewer, new { name = "x" }), "modify");
        AssertForbidden(await _web.V1WithTokenAsync(HttpMethod.Post, "vendor-registry/refresh", viewer), "modify");

        JsonElement renamed = (await _web.V1WithTokenAsync(HttpMethod.Patch, path, editor, new { name = "Printer" }))
            .Expect(HttpStatusCode.OK).Json;
        Assert.Equal("Printer", renamed.GetProperty("name").GetString());
    }

    [Fact]
    public async Task TheVendorRegistry_ReportsTheBundledSnapshot_AndTakesANewInterval()
    {
        string session = await _web.AdminSessionAsync();

        JsonElement registry = (await GetAsync("vendor-registry", session)).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(
            ["version", "refreshedAt", "nextRefreshAt", "refreshIntervalDays", "lastError", "registries"],
            registry.EnumerateObject().Select(static field => field.Name)
        );
        Assert.Equal(16, registry.GetProperty("version").GetString()?.Length);
        Assert.Equal(
            ["maL", "maM", "maS", "iab", "cid"],
            registry.GetProperty("registries").EnumerateArray().Select(static r => r.GetProperty("block").GetString())
        );
        Assert.All(
            registry.GetProperty("registries").EnumerateArray(),
            static r => Assert.True(r.GetProperty("entries").GetInt32() >= 100)
        );

        JsonElement patched = (await PatchAsync("vendor-registry", new { refreshIntervalDays = 7 }, session))
            .Expect(HttpStatusCode.OK).Json;
        Assert.Equal(7, patched.GetProperty("refreshIntervalDays").GetInt32());

        (await PatchAsync("vendor-registry", new { refreshIntervalDays = 30 }, session)).Expect(HttpStatusCode.OK);
    }

    [Theory]
    [InlineData("{\"refreshIntervalDays\":0}", "Must be from 1 to 365 days.")]
    [InlineData("{\"refreshIntervalDays\":366}", "Must be from 1 to 365 days.")]
    [InlineData("{\"refreshIntervalDays\":7.5}", "Must be a whole number.")]
    [InlineData("{\"refreshIntervalDays\":\"7\"}", "Must be a whole number.")]
    [InlineData("{\"refreshIntervalDays\":null}", "Must be a whole number.")]
    public async Task ABadRefreshInterval_IsRefused(string body, string message)
    {
        V1Reply reply = await PatchAsync(
            "vendor-registry",
            new StringContent(body, Encoding.UTF8, "application/json"),
            await _web.AdminSessionAsync()
        );

        reply.Expect(HttpStatusCode.UnprocessableEntity, "validation-failed");
        Assert.Equal(message, reply.Json.GetProperty("errors").GetProperty("refreshIntervalDays")[0].GetString());
    }

    /// <summary>The harness's IEEE answers nothing, so a refresh fails, keeps the snapshot, and says so.</summary>
    [Fact]
    public async Task ARefresh_IsAccepted_AndItsOutcomeArrivesAsANotice()
    {
        string session = await _web.AdminSessionAsync();
        string? version = (await GetAsync("vendor-registry", session)).Json.GetProperty("version").GetString();
        await using EventStream stream = await EventStream.OpenAsync(_web, session);

        (await _web.V1Async(HttpMethod.Post, "vendor-registry/refresh", session: session))
            .Expect(HttpStatusCode.Accepted);

        (string name, string data) = await stream.NextEventAsync();
        Assert.Equal("notice", name);
        using JsonDocument notice = JsonDocument.Parse(data);
        Assert.Equal("error", notice.RootElement.GetProperty("level").GetString());
        string? message = notice.RootElement.GetProperty("message").GetString();
        Assert.EndsWith("Porter couldn't reach IEEE.", message, StringComparison.Ordinal);

        JsonElement registry = (await GetAsync("vendor-registry", session)).Json;
        Assert.Equal("Porter couldn't reach IEEE.", registry.GetProperty("lastError").GetString());
        Assert.Equal(version, registry.GetProperty("version").GetString());
    }

    private async Task SeeAsync(params (string Address, string Mac)[] entries)
    {
        _arp.Set(entries);
        await Host.Devices.PollAsync(TestContext.Current.CancellationToken);
    }

    private Task<V1Reply> GetAsync(string path, string session) =>
        _web.V1Async(HttpMethod.Get, path, session: session);

    private Task<V1Reply> PatchAsync(string path, object body, string session) =>
        _web.V1Async(HttpMethod.Patch, path, body, session);

    private async Task<JsonElement[]> ListAsync(string session) =>
        [.. (await GetAsync("devices", session)).Expect(HttpStatusCode.OK).Json.GetProperty("items").EnumerateArray()];

    private static JsonElement ByMac(JsonElement[] items, string mac) =>
        Assert.Single(items, item => item.GetProperty("mac").GetString() == mac);

    private static string Id(JsonElement device) => device.GetProperty("id").GetString() ?? "";

    private static void AssertForbidden(V1Reply reply, string flag)
    {
        reply.Expect(HttpStatusCode.Forbidden, "forbidden");
        JsonElement required = reply.Json.GetProperty("required");
        Assert.Equal("devices", required.GetProperty("section").GetString());
        Assert.Equal(flag, required.GetProperty("flag").GetString());
    }
}
