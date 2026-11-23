using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using DnsServerCore.Api;
using DnsServerCore.Tests.Auth;
using Xunit;

namespace DnsServerCore.Tests.Api;

/// <summary>
/// The /api/v1 JSON conventions: camelCase names, lowerCamel enum strings, RFC 3339 UTC timestamps with
/// milliseconds, and every field present with null for no value.
/// </summary>
public sealed class JsonConventionTests : IClassFixture<RunningWebService>
{
    private static readonly string[] Sections =
    [
        "administration",
        "apps",
        "blocking",
        "cache",
        "dashboard",
        "devices",
        "dhcp",
        "dnsClient",
        "logs",
        "settings",
        "zones",
    ];

    private readonly WebServiceHarness _web;

    public JsonConventionTests(RunningWebService running)
    {
        _web = running.Harness;
    }

    [Fact]
    public async Task Me_HasEveryFieldInCamelCase_AndEverySectionsFlags()
    {
        string user = await _web.CreateUserAsync("json-me");
        string session = await _web.ConsoleSignInAsync(user);

        V1Reply reply = (await _web.V1Async(HttpMethod.Get, "me", session: session)).Expect(HttpStatusCode.OK);

        Assert.Equal("application/json; charset=utf-8", reply.ContentType);
        Assert.Equal("no-store", reply.Header("Cache-Control"));
        JsonElement me = reply.Json;
        Assert.Equal(
            ["username", "displayName", "type", "groups", "permissions", "totpEnabled", "idleTimeoutSeconds"],
            me.EnumerateObject().Select(static field => field.Name)
        );
        Assert.Equal(user, me.GetProperty("username").GetString());
        Assert.Equal("local", me.GetProperty("type").GetString());
        Assert.Equal(["Everyone"], me.GetProperty("groups").EnumerateArray().Select(static g => g.GetString()));
        Assert.False(me.GetProperty("totpEnabled").GetBoolean());
        Assert.Equal(1800, me.GetProperty("idleTimeoutSeconds").GetInt32());

        JsonElement permissions = me.GetProperty("permissions");
        Assert.Equal(Sections, permissions.EnumerateObject().Select(static section => section.Name));
        Assert.All(
            permissions.EnumerateObject(),
            static section => Assert.Equal(
                ["view", "modify", "delete"],
                section.Value.EnumerateObject().Select(static flag => flag.Name)
            )
        );
        Assert.True(permissions.GetProperty("zones").GetProperty("view").GetBoolean());
        Assert.False(permissions.GetProperty("zones").GetProperty("modify").GetBoolean());
        Assert.False(permissions.GetProperty("settings").GetProperty("view").GetBoolean());
    }

    [Fact]
    public void Responses_WriteEnumsInLowerCamelAndKeepEveryField()
    {
        MeResponse me = new(
            "sso-user@example.test",
            "SSO User",
            ApiUserType.Keycloak,
            ["DNS Administrators", "Everyone"],
            new Dictionary<string, SectionFlags> { ["zones"] = new(true, true, false) },
            false,
            900
        );

        string json = JsonSerializer.Serialize(me, ApiJson.TypeInfo<MeResponse>());

        Assert.Equal(
            Compact(
                """
                {
                  "username": "sso-user@example.test",
                  "displayName": "SSO User",
                  "type": "keycloak",
                  "groups": ["DNS Administrators", "Everyone"],
                  "permissions": { "zones": { "view": true, "modify": true, "delete": false } },
                  "totpEnabled": false,
                  "idleTimeoutSeconds": 900
                }
                """
            ),
            json
        );
    }

    [Fact]
    public void NullFields_AreWrittenAsNull()
    {
        LocalSignInRequest request = new(null, null, null);

        string json = JsonSerializer.Serialize(request, ApiJson.TypeInfo<LocalSignInRequest>());

        Assert.Equal("""{"username":null,"password":null,"totp":null}""", json);
    }

    [Theory]
    [InlineData("""{"username":"a","password":"b","totp":null,"futureField":1}""", "a", null)]
    [InlineData("""{"Username":"a","PASSWORD":"b","totp":"123456"}""", "a", "123456")]
    public void Requests_IgnoreUnknownFieldsAndNameCase(string json, string username, string? totp)
    {
        LocalSignInRequest? request = JsonSerializer.Deserialize(json, ApiJson.TypeInfo<LocalSignInRequest>());

        Assert.Equal(new LocalSignInRequest(username, "b", totp), request);
    }

    [Theory]
    [InlineData(2026, 11, 19, 14, 2, 11, 204, 9999, DateTimeKind.Utc, "2026-11-19T14:02:11.204Z")]
    [InlineData(2026, 1, 2, 3, 4, 5, 0, 0, DateTimeKind.Utc, "2026-01-02T03:04:05.000Z")]
    [InlineData(999, 12, 31, 23, 59, 59, 999, 0, DateTimeKind.Utc, "0999-12-31T23:59:59.999Z")]
    public void Timestamps_AreUtcWithMilliseconds(
        int year,
        int month,
        int day,
        int hour,
        int minute,
        int second,
        int millisecond,
        int extraTicks,
        DateTimeKind kind,
        string expected
    )
    {
        DateTime value = new DateTime(year, month, day, hour, minute, second, millisecond, kind).AddTicks(extraTicks);

        Assert.Equal("\"" + expected + "\"", JsonSerializer.Serialize(value, TimestampOptions()));
        Assert.Equal(expected, ApiJson.FormatTimestamp(value));
    }

    [Fact]
    public void LocalTimestamps_AreWrittenInUtc()
    {
        DateTime utc = new(2026, 11, 19, 14, 2, 11, 204, DateTimeKind.Utc);

        Assert.Equal("\"2026-11-19T14:02:11.204Z\"", JsonSerializer.Serialize(utc.ToLocalTime(), TimestampOptions()));
    }

    [Theory]
    [InlineData("\"2026-11-19T09:02:11.204-05:00\"")]
    [InlineData("\"2026-11-19T14:02:11.204Z\"")]
    [InlineData("\"2026-11-19T15:02:11.204+01:00\"")]
    public void Timestamps_AreReadIntoUtc(string json)
    {
        DateTime value = JsonSerializer.Deserialize<DateTime>(json, TimestampOptions());

        Assert.Equal(DateTimeKind.Utc, value.Kind);
        Assert.Equal(new DateTime(2026, 11, 19, 14, 2, 11, 204, DateTimeKind.Utc), value);
    }

    private static JsonSerializerOptions TimestampOptions() =>
        new() { Converters = { new Rfc3339DateTimeConverter() } };

    /// <summary>The JSON without whitespace, keeping its field order.</summary>
    private static string Compact(string json)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        return JsonSerializer.Serialize(document.RootElement);
    }
}
