using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using DnsServerCore.Auth;
using DnsServerCore.Tests.Auth;
using Xunit;

namespace DnsServerCore.Tests.Api;

/// <summary>
/// /api/v1/settings/sign-in: the Keycloak group map and the idle timeout, with the client secret write-only. Single
/// sign-on stays off here, so no change restarts the web service.
/// </summary>
public sealed class SignInSettingsTests : IClassFixture<RunningWebService>
{
    private readonly WebServiceHarness _web;

    public SignInSettingsTests(RunningWebService running)
    {
        _web = running.Harness;
    }

    [Fact]
    public async Task TheGroupMapAndIdleTimeout_AreReadAndReplaced()
    {
        string admin = await _web.AdminSessionAsync();

        JsonElement before = (await _web.V1Async(HttpMethod.Get, "settings/sign-in", session: admin))
            .Expect(HttpStatusCode.OK).Json;
        Assert.Equal(1800, before.GetProperty("idleTimeoutSeconds").GetInt32());
        Assert.False(before.GetProperty("oidc").GetProperty("enabled").GetBoolean());
        Assert.False(before.GetProperty("oidc").GetProperty("clientSecretSet").GetBoolean());
        Assert.Contains("openid", Strings(before.GetProperty("oidc").GetProperty("scopes")));

        try
        {
            V1Reply replaced = await PutAsync(
                admin,
                Body(
                    900,
                    [new { keycloakGroup = "porter-dns", group = "dns administrators" }],
                    clientSecret: "s3cret-value"
                )
            );

            JsonElement oidc = replaced.Expect(HttpStatusCode.OK).Json.GetProperty("oidc");
            Assert.Equal(900, replaced.Json.GetProperty("idleTimeoutSeconds").GetInt32());
            Assert.True(oidc.GetProperty("clientSecretSet").GetBoolean());
            Assert.DoesNotContain("s3cret-value", replaced.Json.GetRawText(), StringComparison.Ordinal);
            JsonElement entry = Assert.Single(oidc.GetProperty("groupMap").EnumerateArray());
            Assert.Equal("porter-dns", entry.GetProperty("keycloakGroup").GetString());
            Assert.Equal("DNS Administrators", entry.GetProperty("group").GetString());
            Assert.Equal("DNS Administrators", _web.AuthManager.SsoGroupMap?["porter-dns"]);
            V1Reply me = await _web.V1Async(HttpMethod.Get, "me", session: admin);
            Assert.Equal(900, me.Json.GetProperty("idleTimeoutSeconds").GetInt32());

            Assert.True(SecretSet(await PutAsync(admin, Body(900, []))));
            Assert.Null(_web.AuthManager.SsoGroupMap);
            Assert.False(SecretSet(await PutAsync(admin, Body(900, [], clientSecret: ""))));
        }
        finally
        {
            (await PutAsync(admin, Body(1800, []))).Expect(HttpStatusCode.OK);
        }
    }

    [Fact]
    public async Task BadSettings_AreRefused_AndChangeNothing()
    {
        string admin = await _web.AdminSessionAsync();

        V1Reply reply = await PutAsync(admin, Body(30, [new { keycloakGroup = "x", group = "No Such Group" }]));

        reply.Expect(HttpStatusCode.UnprocessableEntity, "validation-failed");
        JsonElement errors = reply.Json.GetProperty("errors");
        Assert.True(errors.TryGetProperty("idleTimeoutSeconds", out _), reply.ToString());
        Assert.True(errors.TryGetProperty("oidc.groupMap", out _), reply.ToString());
        Assert.Equal(AuthManager.DefaultIdleTimeoutSeconds, _web.AuthManager.IdleTimeoutSeconds);

        (await PutAsync(admin, new { idleTimeoutSeconds = 900 }))
            .Expect(HttpStatusCode.UnprocessableEntity, "validation-failed");
    }

    [Fact]
    public async Task Changing_NeedsDeleteOnAdministration()
    {
        string user = await _web.CreateUserAsync("signin-editor");
        User editor = _web.AuthManager.GetUser(user) ?? throw new InvalidOperationException("No user.");
        _web.AuthManager.SetPermission(PermissionSection.Administration, editor, PermissionFlag.ViewModify);
        string session = await _web.ConsoleSignInAsync(user);

        (await _web.V1Async(HttpMethod.Get, "settings/sign-in", session: session)).Expect(HttpStatusCode.OK);
        (await PutAsync(session, Body(900, []))).Expect(HttpStatusCode.Forbidden, "forbidden");
        Assert.Equal(AuthManager.DefaultIdleTimeoutSeconds, _web.AuthManager.IdleTimeoutSeconds);
    }

    private static object Body(int idleTimeoutSeconds, object[] groupMap, string? clientSecret = null)
    {
        Dictionary<string, object?> oidc = new()
        {
            ["enabled"] = false,
            ["authority"] = null,
            ["clientId"] = null,
            ["scopes"] = new[] { "openid", "profile", "email" },
            ["metadataAddress"] = null,
            ["allowSignUp"] = false,
            ["signUpOnlyMappedGroups"] = true,
            ["groupMap"] = groupMap,
        };

        if (clientSecret is not null)
            oidc["clientSecret"] = clientSecret;

        return new { oidc, idleTimeoutSeconds };
    }

    private static bool SecretSet(V1Reply reply) =>
        reply.Expect(HttpStatusCode.OK).Json.GetProperty("oidc").GetProperty("clientSecretSet").GetBoolean();

    private Task<V1Reply> PutAsync(string session, object body) =>
        _web.V1Async(HttpMethod.Put, "settings/sign-in", body, session);

    private static string[] Strings(JsonElement array) =>
        [.. array.EnumerateArray().Select(static item => item.GetString() ?? "")];
}
