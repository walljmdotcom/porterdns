using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Threading.Tasks;
using DnsServerCore.Dns;
using DnsServerCore.Tests.Auth;
using DnsServerCore.Tests.Blocking;
using DnsServerCore.Tests.EndToEnd;
using TechnitiumLibrary.Net.Dns;
using Xunit;

namespace DnsServerCore.Tests.Api;

/// <summary>
/// /api/v1/settings/server: the server's name, where it listens, and defaults for new zones. These tests keep the
/// IPv6 mode as it is, since changing it rebuilds the process-wide UDP socket pool.
/// </summary>
public sealed class ServerSettingsTests : IClassFixture<RunningWebService>
{
    private const string Section = "server";
    private const string Zone = "listen.test";
    private const string Name = "host." + Zone;
    private static readonly TimeSpan ReplyTimeout = TimeSpan.FromSeconds(2);

    private readonly WebServiceHarness _web;

    public ServerSettingsTests(RunningWebService running)
    {
        _web = running.Harness;
    }

    [Fact]
    public async Task TheSettings_AreReadAndReplaced()
    {
        JsonElement before = await SettingsCalls.GetAsync(_web, Section);
        Assert.Equal("porter-auth", before.GetProperty("serverName").GetString());
        string ipv6 = before.GetProperty("ipv6").GetString() ?? "";
        string[] listen = SettingsCalls.Strings(before.GetProperty("listenAddresses"));

        try
        {
            V1Reply replaced = (await SettingsCalls.PutAsync(
                _web,
                Section,
                Body("DNS.Example.Home.", listen, ipv6, responsiblePerson: "dns-admin@example.home")
            )).Expect(HttpStatusCode.OK);

            JsonElement after = await SettingsCalls.GetAsync(_web, Section);
            Assert.Equal(replaced.Json.GetRawText(), after.GetRawText());
            Assert.Equal("dns.example.home", after.GetProperty("serverName").GetString());
            Assert.Equal(1232, after.GetProperty("udpPayloadSize").GetInt32());
            JsonElement zoneDefaults = after.GetProperty("zoneDefaults");
            Assert.Equal("dns-admin@example.home", zoneDefaults.GetProperty("responsiblePerson").GetString());
            Assert.Equal(["10.0.0.0/8"], SettingsCalls.Strings(after.GetProperty("transferAllowedFrom")));
            Assert.Equal(["192.168.1.1"], SettingsCalls.Strings(after.GetProperty("notifyAllowedFrom")));

            DnsServer server = _web.DnsServer;
            Assert.Equal("dns.example.home", server.ServerDomain);
            Assert.Equal(1232, server.UdpPayloadSize);
            Assert.Equal(7200u, server.AuthZoneManager.DefaultRecordTtl);
            Assert.Equal(1800u, server.AuthZoneManager.DefaultNsRecordTtl);
            Assert.Equal(600u, server.AuthZoneManager.DefaultSoaRecordTtl);
            Assert.Equal(400u, server.AuthZoneManager.MinSoaRefresh);
            Assert.Equal(200u, server.AuthZoneManager.MinSoaRetry);
            Assert.Equal("dns-admin@example.home", server.ResponsiblePerson.Address);

            object cleared = Body("dns.example.home", listen, ipv6, responsiblePerson: null);
            (await SettingsCalls.PutAsync(_web, Section, cleared)).Expect(HttpStatusCode.OK);
            Assert.Equal(JsonValueKind.Null, ResponsiblePersonOf(await SettingsCalls.GetAsync(_web, Section)));
            Assert.Equal("hostadmin@dns.example.home", server.ResponsiblePerson.Address);
        }
        finally
        {
            (await SettingsCalls.PutAsync(_web, Section, SettingsCalls.Editable(before))).Expect(HttpStatusCode.OK);
        }
    }

    [Fact]
    public async Task BadValues_AreRefusedPerField_AndChangeNothing()
    {
        JsonElement before = await SettingsCalls.GetAsync(_web, Section);
        string ipv6 = before.GetProperty("ipv6").GetString() ?? "";

        IReadOnlyList<string> fields = await SettingsCalls.RefusedFieldsAsync(
            _web,
            Section,
            new
            {
                serverName = "192.168.1.2",
                listenAddresses = new[] { "127.0.0.1:853" },
                ipv6 = "sometimes",
                udpPayloadSize = 511,
                defaultRecordTtl = -1,
                zoneDefaults = new
                {
                    nsTtl = 3_000_000_000,
                    soaTtl = 600,
                    responsiblePerson = "not an address",
                    minimumRefreshSeconds = -1,
                    minimumRetrySeconds = 60,
                },
                transferAllowedFrom = new[] { "10.0.0.0/40" },
                notifyAllowedFrom = new[] { "" },
            }
        );

        Assert.Equal(
            [
                "defaultRecordTtl", "ipv6", "listenAddresses", "notifyAllowedFrom", "serverName",
                "transferAllowedFrom", "udpPayloadSize", "zoneDefaults.minimumRefreshSeconds", "zoneDefaults.nsTtl",
                "zoneDefaults.responsiblePerson",
            ],
            fields.Order(StringComparer.Ordinal)
        );

        foreach (string[] listen in new[] { Array.Empty<string>(), ["127.0.0.1:99999"], ["host.home:53"] })
        {
            Assert.Equal(
                ["listenAddresses"],
                await SettingsCalls.RefusedFieldsAsync(_web, Section, Body("porter-auth", listen, ipv6, null))
            );
        }

        await SettingsCalls.AssertUnchangedAsync(_web, Section, before);
    }

    [Fact]
    public async Task ANewListenAddress_TakesOverAnsweringQueries()
    {
        JsonElement before = await SettingsCalls.GetAsync(_web, Section);
        string ipv6 = before.GetProperty("ipv6").GetString() ?? "";
        LoopbackServer.AddZone(_web.DnsServer, Zone, Name, "192.168.7.7");
        IPEndPoint oldEndPoint = _web.DnsServer.LocalEndPoints[0];
        IPEndPoint newEndPoint = new(IPAddress.Loopback, LoopbackPorts.Free());

        try
        {
            V1Reply reply = (await SettingsCalls.PutAsync(
                _web,
                Section,
                Body("porter-auth", [newEndPoint.ToString()], ipv6, null)
            )).Expect(HttpStatusCode.OK);
            Assert.Equal([newEndPoint.ToString()], SettingsCalls.Strings(reply.Json.GetProperty("listenAddresses")));

            await DnsRequest.WaitUntilAsync(
                async () => (await AskAsync(newEndPoint)) is not null,
                "the server to answer on " + newEndPoint
            );
            DnsDatagram? answer = await AskAsync(newEndPoint);
            Assert.NotNull(answer);
            Assert.Single(answer.Answer);
            Assert.Null(await AskAsync(oldEndPoint));
        }
        finally
        {
            (await SettingsCalls.PutAsync(_web, Section, SettingsCalls.Editable(before))).Expect(HttpStatusCode.OK);
            await DnsRequest.WaitUntilAsync(
                async () => (await AskAsync(oldEndPoint)) is not null,
                "the server to answer on " + oldEndPoint + " again"
            );
            _web.DnsServer.AuthZoneManager.DeleteZone(Zone);
        }
    }

    [Fact]
    public async Task AListenAddressAnotherSocketHolds_IsRefused_AndChangesNothing()
    {
        JsonElement before = await SettingsCalls.GetAsync(_web, Section);
        string ipv6 = before.GetProperty("ipv6").GetString() ?? "";
        using UdpClient holder = new(new IPEndPoint(IPAddress.Loopback, 0));
        IPEndPoint held = (IPEndPoint)(holder.Client.LocalEndPoint ?? throw new InvalidOperationException("Not bound."));
        string[] listen = [.. SettingsCalls.Strings(before.GetProperty("listenAddresses")), held.ToString()];

        V1Reply reply = (await SettingsCalls.PutAsync(_web, Section, Body("other-name", listen, ipv6, null)))
            .Expect(HttpStatusCode.Conflict, "port-in-use");

        Assert.True(reply.Json.GetProperty("errors").TryGetProperty("listenAddresses", out _), reply.ToString());
        await SettingsCalls.AssertUnchangedAsync(_web, Section, before);
    }

    private static JsonValueKind ResponsiblePersonOf(JsonElement body) =>
        body.GetProperty("zoneDefaults").GetProperty("responsiblePerson").ValueKind;

    private static async Task<DnsDatagram?> AskAsync(IPEndPoint endPoint) =>
        await LoopbackServer.SendUdpAsync(endPoint, LoopbackServer.Question(Name, IPAddress.Loopback), ReplyTimeout);

    private static object Body(string serverName, string[] listenAddresses, string ipv6, string? responsiblePerson)
        => new
        {
            serverName,
            listenAddresses,
            ipv6,
            udpPayloadSize = 1232,
            defaultRecordTtl = 7200,
            zoneDefaults = new
            {
                nsTtl = 1800,
                soaTtl = 600,
                responsiblePerson,
                minimumRefreshSeconds = 400,
                minimumRetrySeconds = 200,
            },
            transferAllowedFrom = new[] { "10.0.0.0/8" },
            notifyAllowedFrom = new[] { "192.168.1.1" },
        };
}
