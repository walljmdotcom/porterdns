using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Threading.Tasks;
using DnsServerCore.Tests.Auth;
using TechnitiumLibrary.Net.Dns;
using Xunit;

namespace DnsServerCore.Tests.Api;

/// <summary>/api/v1/settings/tsig-keys, whose secrets are write-only.</summary>
public sealed class TsigKeySettingsTests : IClassFixture<RunningWebService>
{
    private const string Section = "tsig-keys";
    private const string GivenSecret = "c2VjcmV0LXNlY3JldC1zZWNyZXQtc2VjcmV0IQ==";

    private readonly WebServiceHarness _web;

    public TsigKeySettingsTests(RunningWebService running)
    {
        _web = running.Harness;
    }

    [Fact]
    public async Task AKeyWithoutASecret_GetsOne_ShownOnlyInTheResponseThatMadeIt()
    {
        try
        {
            V1Reply created = (await Put(
                Key("Transfer.Home.", "hmac-sha512", null),
                Key("update-key", "hmac-sha256", GivenSecret)
            )).Expect(HttpStatusCode.OK);

            JsonElement generated = Assert.Single(created.Json.GetProperty("generatedSecrets").EnumerateArray());
            Assert.Equal("transfer.home", generated.GetProperty("name").GetString());
            string secret = generated.GetProperty("secret").GetString() ?? "";
            Assert.Equal(64, Convert.FromBase64String(secret).Length);

            JsonElement read = await SettingsCalls.GetAsync(_web, Section);
            Assert.Equal(created.Json.GetProperty("keys").GetRawText(), read.GetProperty("keys").GetRawText());
            Assert.DoesNotContain(secret, read.GetRawText(), StringComparison.Ordinal);
            Assert.DoesNotContain(GivenSecret, read.GetRawText(), StringComparison.Ordinal);
            Assert.DoesNotContain(GivenSecret, created.Json.GetRawText(), StringComparison.Ordinal);
            Assert.All(
                read.GetProperty("keys").EnumerateArray(),
                static key => Assert.True(key.GetProperty("secretSet").GetBoolean())
            );
            Assert.Equal(
                ["transfer.home", "update-key"],
                read.GetProperty("keys").EnumerateArray().Select(static key => key.GetProperty("name").GetString())
            );

            TsigKey made = _web.DnsServer.TsigKeys["transfer.home"];
            Assert.Equal(secret, made.SharedSecret);
            Assert.Equal(TsigAlgorithm.HMAC_SHA512, made.Algorithm);
            Assert.Equal(GivenSecret, _web.DnsServer.TsigKeys["update-key"].SharedSecret);

            // Without a secret, a key that exists keeps its own, even under a new algorithm, and one left out is gone.
            V1Reply kept = (await Put(Key("transfer.home", "hmac-sha256", null))).Expect(HttpStatusCode.OK);
            Assert.Empty(kept.Json.GetProperty("generatedSecrets").EnumerateArray());
            TsigKey after = Assert.Single(_web.DnsServer.TsigKeys.Values);
            Assert.Equal(secret, after.SharedSecret);
            Assert.Equal("hmac-sha256", after.AlgorithmName);

            (await Put(Key("transfer.home", "hmac-sha256", GivenSecret))).Expect(HttpStatusCode.OK);
            Assert.Equal(GivenSecret, _web.DnsServer.TsigKeys["transfer.home"].SharedSecret);
        }
        finally
        {
            (await Put()).Expect(HttpStatusCode.OK);
        }

        Assert.Null(_web.DnsServer.TsigKeys);
        Assert.Empty((await SettingsCalls.GetAsync(_web, Section)).GetProperty("keys").EnumerateArray());
    }

    [Fact]
    public async Task BadKeys_AreRefusedPerField_AndChangeNothing()
    {
        JsonElement before = await SettingsCalls.GetAsync(_web, Section);

        IReadOnlyList<string> fields = await SettingsCalls.RefusedFieldsAsync(
            _web,
            Section,
            new
            {
                keys = new object?[]
                {
                    Key("bad name!", "hmac-sha256", null),
                    Key("algorithm-key", "gss-tsig", null),
                    Key("secret-key", "hmac-sha1", "not base64 at all"),
                    Key("twice-key", "hmac-sha256", null),
                    Key("Twice-Key.", "hmac-sha256", null),
                    Key("", "hmac-sha256", null),
                    null,
                },
            }
        );

        Assert.Equal(
            ["keys[0].name", "keys[1].algorithm", "keys[2].secret", "keys[4].name", "keys[5].name", "keys[6]"],
            fields.Order(StringComparer.Ordinal)
        );
        await SettingsCalls.AssertUnchangedAsync(_web, Section, before);
        Assert.Equal(["keys"], await SettingsCalls.RefusedFieldsAsync(_web, Section, new { }));
    }

    private Task<V1Reply> Put(params object[] keys) => SettingsCalls.PutAsync(_web, Section, new { keys });

    private static object Key(string name, string algorithm, string? secret) =>
        secret is null ? new { name, algorithm } : new { name, algorithm, secret };
}
