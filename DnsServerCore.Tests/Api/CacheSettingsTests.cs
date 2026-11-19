using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Threading.Tasks;
using DnsServerCore.Dns;
using DnsServerCore.Tests.Auth;
using Xunit;

namespace DnsServerCore.Tests.Api;

/// <summary>/api/v1/settings/cache: how much the cache keeps, for how long, and when it serves stale answers.</summary>
public sealed class CacheSettingsTests : IClassFixture<RunningWebService>
{
    private const string Section = "cache";

    private readonly WebServiceHarness _web;

    public CacheSettingsTests(RunningWebService running)
    {
        _web = running.Harness;
    }

    [Fact]
    public async Task TheSettings_AreReadAndReplaced_AndReachTheCache()
    {
        JsonElement before = await SettingsCalls.GetAsync(_web, Section);

        try
        {
            V1Reply replaced = (await SettingsCalls.PutAsync(_web, Section, Body(250000, 30, 86400, 120, 3600)))
                .Expect(HttpStatusCode.OK);
            Assert.Equal(replaced.Json.GetRawText(), (await SettingsCalls.GetAsync(_web, Section)).GetRawText());
            Assert.Equal(250000, replaced.Json.GetProperty("maxEntries").GetInt64());
            Assert.Equal(3600, replaced.Json.GetProperty("serveStaleMaxSeconds").GetInt64());

            DnsServer server = _web.DnsServer;
            Assert.Equal(250000, server.CacheZoneManager.MaximumEntries);
            Assert.Equal(30u, server.CacheZoneManager.MinimumRecordTtl);
            Assert.Equal(86400u, server.CacheZoneManager.MaximumRecordTtl);
            Assert.Equal(120u, server.CacheZoneManager.NegativeRecordTtl);
            Assert.Equal(3600u, server.CacheZoneManager.ServeStaleTtl);
            Assert.False(server.ServeStale);
            Assert.True(server.EnableCachePrefetch);
        }
        finally
        {
            (await SettingsCalls.PutAsync(_web, Section, SettingsCalls.Editable(before))).Expect(HttpStatusCode.OK);
        }

        await SettingsCalls.AssertUnchangedAsync(_web, Section, before);
    }

    [Fact]
    public async Task BadValues_AreRefusedPerField_AndChangeNothing()
    {
        JsonElement before = await SettingsCalls.GetAsync(_web, Section);

        IReadOnlyList<string> fields = await SettingsCalls.RefusedFieldsAsync(
            _web,
            Section,
            Body(-1, -5, 3_000_000_000, -1, 7 * 86400 + 1)
        );
        Assert.Equal(
            ["maxEntries", "maximumTtl", "minimumTtl", "negativeTtl", "serveStaleMaxSeconds"],
            fields.Order(StringComparer.Ordinal)
        );

        Assert.Equal(["maximumTtl"], await SettingsCalls.RefusedFieldsAsync(_web, Section, Body(0, 600, 60, 0, 0)));
        await SettingsCalls.AssertUnchangedAsync(_web, Section, before);
    }

    private static object Body(long maxEntries, long minimumTtl, long maximumTtl, long negativeTtl, long stale) =>
        new
        {
            maxEntries,
            minimumTtl,
            maximumTtl,
            negativeTtl,
            serveStale = false,
            serveStaleMaxSeconds = stale,
            prefetch = true,
        };
}
