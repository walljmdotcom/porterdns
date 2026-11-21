using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using DnsServerCore.Api;
using DnsServerCore.Tests.Auth;
using DnsServerCore.Tests.Devices;
using Xunit;

namespace DnsServerCore.Tests.Api;

/// <summary>What /api/v1/devices and /api/v1/vendor-registry report survives the server restarting.</summary>
public sealed class DeviceRestartTests
{
    private const string TabletMac = "3C:24:F0:00:00:20";

    [Fact]
    public async Task ARestart_KeepsTheDevices_TheirNames_AndTheVendorRegistryState()
    {
        FakeArpSource arp = new();
        await using WebServiceHarness web = await WebServiceHarness.StartAsync(arp: arp);
        IApiHost host = web.WebService;
        arp.Set(("192.168.1.20", TabletMac), ("192.168.1.21", "70:B3:D5:12:3F:01"));
        await host.Devices.PollAsync(TestContext.Current.CancellationToken);

        string session = await web.AdminSessionAsync();
        JsonElement[] before = await ListAsync(web, session);
        string id = Assert.Single(before, static d => d.GetProperty("mac").GetString() == TabletMac)
            .GetProperty("id").GetString() ?? "";
        (await web.V1Async(HttpMethod.Patch, "devices/" + id, new { name = "Kitchen tablet" }, session))
            .Expect(HttpStatusCode.OK);
        (await web.V1Async(HttpMethod.Patch, "vendor-registry", new { refreshIntervalDays = 9 }, session))
            .Expect(HttpStatusCode.OK);
        await host.VendorRegistry.RefreshAsync();

        arp.Set();
        await web.WebService.StopAsync();
        await web.WebService.StartAsync(throwIfBindFails: true);

        JsonElement[] after = await ListAsync(web, session);
        Assert.Equal(
            before.Select(static d => d.GetProperty("id").GetString()).Order(),
            after.Select(static d => d.GetProperty("id").GetString()).Order()
        );
        JsonElement tablet = (await web.V1Async(HttpMethod.Get, "devices/" + id, session: session))
            .Expect(HttpStatusCode.OK).Json;
        Assert.Equal("Kitchen tablet", tablet.GetProperty("name").GetString());
        Assert.Equal("console", tablet.GetProperty("nameSource").GetString());
        Assert.Equal(TabletMac, tablet.GetProperty("mac").GetString());
        Assert.Equal(
            ["192.168.1.20"],
            tablet.GetProperty("addresses").EnumerateArray().Select(static a => a.GetString())
        );

        JsonElement registry = (await web.V1Async(HttpMethod.Get, "vendor-registry", session: session))
            .Expect(HttpStatusCode.OK).Json;
        Assert.Equal(9, registry.GetProperty("refreshIntervalDays").GetInt32());
        Assert.Equal("Porter couldn't reach IEEE.", registry.GetProperty("lastError").GetString());
    }

    private static async Task<JsonElement[]> ListAsync(WebServiceHarness web, string session) =>
        [
            .. (await web.V1Async(HttpMethod.Get, "devices", session: session))
                .Expect(HttpStatusCode.OK).Json.GetProperty("items").EnumerateArray(),
        ];
}
