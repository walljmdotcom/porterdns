using System;
using System.IO;
using System.Net;
using System.Threading.Tasks;
using DnsServerCore.Dns.Zones;
using DnsServerCore.Tests.Auth;
using DnsServerCore.Tests.Devices;
using DnsServerCore.Tests.Dhcp;
using DnsServerCore.Tests.EndToEnd;
using DnsServerCore.Tests.Zones;
using Xunit;

namespace DnsServerCore.Tests.Api;

/// <summary>
/// A server's first start, with no webservice.config, which takes the console's defaults and DNS_SERVER_* variables.
/// The variables put the console on loopback; they are process-wide, so the collection runs alone.
/// </summary>
[Collection(nameof(ProcessWideStateCollection))]
public sealed class FirstStartTests
{
    private static readonly string[] ConsoleVariables =
    [
        "DNS_SERVER_WEB_SERVICE_LOCAL_ADDRESSES",
        "DNS_SERVER_WEB_SERVICE_HTTP_PORT",
        "DNS_SERVER_WEB_SERVICE_HTTPS_PORT",
    ];

    /// <summary>
    /// On Unix, the first start makes the ntp.org forwarder zone that turns off DNSSEC validation for it, and it is in
    /// porter.db and still there after a restart.
    /// </summary>
    [Fact]
    public async Task OnUnix_TheFirstStartKeepsTheNtpForwarderZone()
    {
        Assert.SkipUnless(Environment.OSVersion.Platform == PlatformID.Unix, "The zone is made on Unix only.");

        using ConfigFolder folder = new();
        await WebServiceHarness.WriteConfigAsync(folder, LoopbackPorts.Free(), LoopbackPorts.Free(), null);
        File.Delete(folder.PathOf("webservice.config"));

        Environment.SetEnvironmentVariable(ConsoleVariables[0], IPAddress.Loopback.ToString());
        Environment.SetEnvironmentVariable(ConsoleVariables[1], LoopbackPorts.Free().ToString());
        Environment.SetEnvironmentVariable(ConsoleVariables[2], LoopbackPorts.Free().ToString());
        try
        {
            await using DnsWebService webService = new(false, folder.Path)
            {
                ArpSource = new FakeArpSource(),
                VendorRegistryHttpHandler = FakeIeee.Unreachable,
                DhcpNetwork = new FakeDhcpNetwork(),
            };

            await webService.StartAsync(throwIfBindFails: true);
            Assert.Equal(AuthZoneType.Forwarder, WebServiceHarness.DnsServerOf(webService).AuthZoneManager.GetAuthZoneInfo("ntp.org")?.Type);
            Assert.Contains("ntp.org", await ZoneStore.NamesAsync(folder.Path));

            await webService.StopAsync();
            await webService.StartAsync(throwIfBindFails: true);
            Assert.Equal(AuthZoneType.Forwarder, WebServiceHarness.DnsServerOf(webService).AuthZoneManager.GetAuthZoneInfo("ntp.org")?.Type);
        }
        finally
        {
            foreach (string variable in ConsoleVariables)
                Environment.SetEnvironmentVariable(variable, null);
        }
    }
}
