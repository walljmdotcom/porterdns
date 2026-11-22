using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using DnsServerCore.Auth;
using DnsServerCore.Tests.Auth;
using Xunit;

namespace DnsServerCore.Tests.Api;

/// <summary>
/// /api/v1 tokens: made from a console session with their own permission set, sent as bearer tokens, and holding at
/// each use only what both the token and its maker hold.
/// </summary>
public sealed class TokenTests : IClassFixture<RunningWebService>
{
    private static readonly object DashboardView = new { dashboard = WebServiceHarness.Flags(true) };

    private readonly WebServiceHarness _web;

    public TokenTests(RunningWebService running)
    {
        _web = running.Harness;
    }

    [Fact]
    public async Task Creating_ShowsTheSecretOnce_AndStoresOnlyItsHash()
    {
        string user = await _web.CreateUserAsync("tok-secret");
        string session = await _web.ConsoleSignInAsync(user);

        V1Reply created = await _web.V1Async(
            HttpMethod.Post,
            "tokens",
            new { name = "grafana", permissions = DashboardView, expiresAt = (string?)null },
            session
        );

        created.Expect(HttpStatusCode.Created);
        string secret = created.Json.GetProperty("token").GetString() ?? "";
        Assert.Matches("^pt_[a-z2-7]{52}$", secret);
        Assert.Equal("grafana", created.Json.GetProperty("name").GetString());
        Assert.Equal(user, created.Json.GetProperty("createdBy").GetString());
        Assert.Equal(JsonValueKind.Null, created.Json.GetProperty("lastUsedAt").ValueKind);

        string hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.ASCII.GetBytes(secret)));
        Assert.Equal(hash, StoredTokenOf(user).Token);

        V1Reply listed = await _web.V1Async(HttpMethod.Get, "tokens", session: session);
        JsonElement item = Assert.Single(Items(listed));
        Assert.False(item.TryGetProperty("token", out _));
        Assert.DoesNotContain(secret, listed.Json.GetRawText(), StringComparison.Ordinal);
        Assert.Equal(created.Json.GetProperty("id").GetString(), item.GetProperty("id").GetString());

        // The create returned, so porter.db already holds the token: by its hash, and nowhere its secret.
        string folder = _web.WebService.ConfigFolder;
        List<object?[]> stored = await AuthStore.RowsAsync(folder, "SELECT token FROM auth_sessions WHERE type = 16");
        Assert.Contains(stored, row => hash.Equals(row[0]));

        foreach (string file in Directory.GetFiles(folder, "porter.db*"))
        {
            byte[] bytes = await File.ReadAllBytesAsync(file, TestContext.Current.CancellationToken);
            Assert.DoesNotContain(secret[3..], Encoding.Latin1.GetString(bytes), StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("settings", true, false, false)]
    [InlineData("dashboard", true, true, false)]
    [InlineData("administration", false, false, true)]
    public async Task ATokenWiderThanItsMaker_IsRefusedAtCreation(string section, bool view, bool modify, bool delete)
    {
        string user = await _web.CreateUserAsync("tok-wide-" + section);
        string session = await _web.ConsoleSignInAsync(user);
        Dictionary<string, object> permissions = new()
        {
            ["dashboard"] = WebServiceHarness.Flags(true),
            [section] = WebServiceHarness.Flags(view, modify, delete),
        };

        V1Reply reply = await _web.V1Async(HttpMethod.Post, "tokens", new { name = "wide", permissions }, session);

        reply.Expect(HttpStatusCode.UnprocessableEntity, "validation-failed");
        Assert.True(reply.Json.GetProperty("errors").TryGetProperty("permissions." + section, out _), reply.ToString());
        Assert.DoesNotContain(_web.AuthManager.Sessions, s => IsTokenOf(s, user));
    }

    [Theory]
    [InlineData("""{"name":"x","permissions":{"blocking":{"view":true}}}""", "permissions.blocking")]
    [InlineData("""{"name":"","permissions":{}}""", "name")]
    [InlineData("""{"name":"x"}""", "permissions")]
    [InlineData("""{"name":"x","permissions":{},"expiresAt":"2001-01-01T00:00:00.000Z"}""", "expiresAt")]
    public async Task ABadRequest_NamesTheField(string body, string field)
    {
        string session = await _web.ConsoleSignInAsync(await _web.CreateUserAsync("tok-bad-" + field.Length));

        V1Reply reply = await _web.V1Async(HttpMethod.Post, "tokens", Json(body), session);

        reply.Expect(HttpStatusCode.UnprocessableEntity, "validation-failed");
        Assert.True(reply.Json.GetProperty("errors").TryGetProperty(field, out _), reply.ToString());
    }

    [Fact]
    public async Task AToken_HoldsOnlyWhatItAndItsMakerBothHold_AtEachUse()
    {
        string user = await _web.CreateUserAsync("tok-narrowed");
        User maker = UserNamed(user);
        _web.AuthManager.SetPermission(PermissionSection.Administration, maker, PermissionFlag.View);
        string session = await _web.ConsoleSignInAsync(user);

        (_, string both) = await _web.CreateApiTokenAsync(
            session,
            new { administration = WebServiceHarness.Flags(true), dashboard = WebServiceHarness.Flags(true) }
        );
        (_, string dashboardOnly) = await _web.CreateApiTokenAsync(session, DashboardView);

        (await UseAsync(both, "users")).Expect(HttpStatusCode.OK);
        AssertForbidden(await UseAsync(dashboardOnly, "users"), "administration", "view");

        _web.AuthManager.RemovePermission(PermissionSection.Administration, maker);

        AssertForbidden(await UseAsync(both, "users"), "administration", "view");
        (await UseAsync(both, "metrics")).Expect(HttpStatusCode.OK);

        V1Reply me = await UseAsync(both, "me");
        JsonElement permissions = me.Expect(HttpStatusCode.OK).Json.GetProperty("permissions");
        Assert.False(permissions.GetProperty("administration").GetProperty("view").GetBoolean());
        Assert.True(permissions.GetProperty("dashboard").GetProperty("view").GetBoolean());
        Assert.False(permissions.GetProperty("zones").GetProperty("view").GetBoolean());
    }

    [Fact]
    public async Task AMakersTokens_StopWhileTheyAreDisabled_AndGoWhenTheyAreDeleted()
    {
        string user = await _web.CreateUserAsync("tok-maker-off");
        string session = await _web.ConsoleSignInAsync(user);
        (_, string token) = await _web.CreateApiTokenAsync(session, DashboardView);
        string admin = await _web.AdminSessionAsync();

        (await _web.V1Async(HttpMethod.Patch, "users/" + user, new { disabled = true }, admin))
            .Expect(HttpStatusCode.OK);
        (await UseAsync(token, "metrics")).Expect(HttpStatusCode.Unauthorized, "unauthenticated");

        (await _web.V1Async(HttpMethod.Patch, "users/" + user, new { disabled = false }, admin))
            .Expect(HttpStatusCode.OK);
        (await UseAsync(token, "metrics")).Expect(HttpStatusCode.OK);

        (await _web.V1Async(HttpMethod.Delete, "users/" + user, session: admin)).Expect(HttpStatusCode.NoContent);
        (await UseAsync(token, "metrics")).Expect(HttpStatusCode.Unauthorized, "unauthenticated");
        Assert.DoesNotContain(_web.AuthManager.Sessions, s => IsTokenOf(s, user));
    }

    /// <summary>
    /// The header's placeholders: 0 the secret, 1 the secret uppercased, 2 one character short, 3 a well-formed token
    /// no one made, 4 the hash the server stores.
    /// </summary>
    [Theory]
    [InlineData(1, "Bearer {0}", true)]
    [InlineData(2, "bearer {0}", true)]
    [InlineData(3, "Bearer  {0} ", true)]
    [InlineData(4, "Basic {0}", false)]
    [InlineData(5, "Bearer {1}", false)]
    [InlineData(6, "Bearer {2}", false)]
    [InlineData(7, "Bearer {3}", false)]
    [InlineData(8, "Bearer {4}", false)]
    [InlineData(9, "Bearer pt_", false)]
    [InlineData(10, "Bearer", false)]
    [InlineData(11, "", false)]
    public async Task BearerAuth_TakesOnlyAWellFormedLiveToken(int run, string headerFormat, bool accepted)
    {
        string user = await _web.CreateUserAsync("tok-bearer-" + run.ToString(CultureInfo.InvariantCulture));
        string session = await _web.ConsoleSignInAsync(user);
        (_, string secret) = await _web.CreateApiTokenAsync(session, DashboardView);
        string unknown = "pt_" + new string('a', 52);

        string header = string.Format(
            CultureInfo.InvariantCulture,
            headerFormat,
            secret,
            secret.ToUpperInvariant(),
            secret[..^1],
            unknown,
            StoredTokenOf(user).Token
        );

        V1Reply reply = await _web.V1Async(
            HttpMethod.Get,
            "metrics",
            configure: request => request.Headers.TryAddWithoutValidation("Authorization", header)
        );

        if (accepted)
            reply.Expect(HttpStatusCode.OK);
        else
            reply.Expect(HttpStatusCode.Unauthorized, "unauthenticated");
    }

    [Fact]
    public async Task AToken_IsNeverReadFromAQueryStringOrACookie()
    {
        string session = await _web.ConsoleSignInAsync(await _web.CreateUserAsync("tok-not-query"));
        (_, string secret) = await _web.CreateApiTokenAsync(session, DashboardView);

        (await _web.V1Async(HttpMethod.Get, "metrics?token=" + secret)).Expect(HttpStatusCode.Unauthorized);
        (await _web.V1Async(HttpMethod.Get, "metrics", session: secret)).Expect(HttpStatusCode.Unauthorized);
    }

    /// <summary>Old-API tokens stay on the old API, and /api/v1 tokens and their stored hashes stay off it.</summary>
    [Fact]
    public async Task OldAndNewTokens_DontStandInForEachOther()
    {
        string user = await _web.CreateUserAsync("tok-crossing");
        string session = await _web.ConsoleSignInAsync(user);
        (_, string secret) = await _web.CreateApiTokenAsync(session, DashboardView);
        string oldToken = (await _web.CallAsync(
            "/api/user/createToken",
            null,
            ("user", user),
            ("pass", WebServiceHarness.UserPassword),
            ("tokenName", "old-script")
        )).EnsureOk().Token;

        Assert.Equal("invalid-token", (await _web.CallAsync("/api/user/session/get", secret)).Status);
        string stored = StoredTokenOf(user).Token;
        Assert.Equal("invalid-token", (await _web.CallAsync("/api/user/session/get", stored)).Status);
        (await _web.CallAsync("/api/user/session/get", oldToken)).EnsureOk();
        (await UseAsync(oldToken, "metrics")).Expect(HttpStatusCode.Unauthorized);
        (await UseAsync(secret, "metrics")).Expect(HttpStatusCode.OK);
    }

    [Fact]
    public async Task WithACookieAndAToken_TheTokenWins()
    {
        string session = await _web.ConsoleSignInAsync(await _web.CreateUserAsync("tok-wins"));
        (_, string token) = await _web.CreateApiTokenAsync(session, DashboardView);

        V1Reply reply = await _web.V1Async(
            HttpMethod.Get,
            "users",
            session: await _web.AdminSessionAsync(),
            configure: request => request.Headers.Authorization = new("Bearer", token)
        );

        AssertForbidden(reply, "administration", "view");
    }

    [Theory]
    [InlineData("POST", "tokens", """{"name":"child","permissions":{}}""")]
    [InlineData("POST", "users", """{"username":"made-by-token","password":"p"}""")]
    [InlineData("PATCH", "users/admin", """{"displayName":"Owned"}""")]
    [InlineData("DELETE", "users/admin", null)]
    [InlineData("POST", "groups", """{"name":"Token Group"}""")]
    [InlineData("PUT", "permissions/settings", """{"users":[],"groups":[]}""")]
    [InlineData("PUT", "zones/example.test/permissions", """{"users":[],"groups":[]}""")]
    [InlineData("PUT", "settings/sign-in", "{}")]
    [InlineData("PUT", "me/password", """{"currentPassword":"a","newPassword":"b"}""")]
    [InlineData("POST", "me/totp", null)]
    [InlineData("POST", "auth/sign-out", null)]
    public async Task AToken_CantChangeWhoHasAccess(string method, string path, string? body)
    {
        (_, string token) = await _web.CreateApiTokenAsync(
            await _web.AdminSessionAsync(),
            new
            {
                administration = WebServiceHarness.Flags(true, true, true),
                settings = WebServiceHarness.Flags(true, true, true),
                zones = WebServiceHarness.Flags(true, true, true),
            },
            "admin " + method + " " + path
        );

        V1Reply reply = await _web.V1WithTokenAsync(new HttpMethod(method), path, token, Json(body));

        reply.Expect(HttpStatusCode.Forbidden, "forbidden");
        Assert.Equal(JsonValueKind.Null, reply.Json.GetProperty("required").ValueKind);
        Assert.Equal("Administrator", _web.AuthManager.GetUser("admin")?.DisplayName);
    }

    [Fact]
    public async Task Revoking_EndsATokenOnItsNextRequest_AndOnlyItsMakerOrAnAdminMayRevoke()
    {
        string session = await _web.ConsoleSignInAsync(await _web.CreateUserAsync("tok-revoke"));
        string other = await _web.ConsoleSignInAsync(await _web.CreateUserAsync("tok-revoke-other"));
        (string ownId, string own) = await _web.CreateApiTokenAsync(session, DashboardView);
        (string adminsId, string adminRevoked) = await _web.CreateApiTokenAsync(session, DashboardView);
        (string selfId, string self) = await _web.CreateApiTokenAsync(session, DashboardView);

        (await _web.V1Async(HttpMethod.Delete, "tokens/" + ownId, session: other))
            .Expect(HttpStatusCode.NotFound, "not-found");
        (await UseAsync(own, "metrics")).Expect(HttpStatusCode.OK);

        (await _web.V1Async(HttpMethod.Delete, "tokens/" + ownId, session: session)).Expect(HttpStatusCode.NoContent);
        (await _web.V1Async(HttpMethod.Delete, "tokens/" + adminsId, session: await _web.AdminSessionAsync()))
            .Expect(HttpStatusCode.NoContent);
        (await _web.V1WithTokenAsync(HttpMethod.Delete, "tokens/" + selfId, self)).Expect(HttpStatusCode.NoContent);

        (await UseAsync(own, "metrics")).Expect(HttpStatusCode.Unauthorized);
        (await UseAsync(adminRevoked, "metrics")).Expect(HttpStatusCode.Unauthorized);
        (await UseAsync(self, "metrics")).Expect(HttpStatusCode.Unauthorized);
        (await _web.V1Async(HttpMethod.Delete, "tokens/" + ownId, session: session)).Expect(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Listing_ShowsYourOwnTokens_OrEveryonesToAnAdmin_WithTheirLastUse()
    {
        string session = await _web.ConsoleSignInAsync(await _web.CreateUserAsync("tok-list"));
        string otherSession = await _web.ConsoleSignInAsync(await _web.CreateUserAsync("tok-list-other"));
        (string id, string token) = await _web.CreateApiTokenAsync(session, DashboardView);
        (string otherId, _) = await _web.CreateApiTokenAsync(otherSession, DashboardView);
        (await UseAsync(token, "metrics")).Expect(HttpStatusCode.OK);

        JsonElement[] mine = Items(await _web.V1Async(HttpMethod.Get, "tokens", session: session));
        string admin = await _web.AdminSessionAsync();
        JsonElement[] all = Items(await _web.V1Async(HttpMethod.Get, "tokens", session: admin));

        JsonElement listed = Assert.Single(mine);
        Assert.Equal(id, listed.GetProperty("id").GetString());
        Assert.Equal("127.0.0.1", listed.GetProperty("lastUsedFrom").GetString());
        Assert.True(listed.GetProperty("lastUsedAt").GetDateTime() > DateTime.UtcNow.AddMinutes(-1));
        JsonElement dashboard = listed.GetProperty("permissions").GetProperty("dashboard");
        Assert.True(dashboard.GetProperty("view").GetBoolean());
        Assert.False(dashboard.GetProperty("modify").GetBoolean());
        Assert.Contains(all, item => item.GetProperty("id").GetString() == id);
        Assert.Contains(all, item => item.GetProperty("id").GetString() == otherId);
    }

    [Fact]
    public async Task Sessions_ListYourOwn_OrEveryonesToAnAdmin_WhoMaySignThemOut()
    {
        string user = await _web.CreateUserAsync("ses-list");
        string session = await _web.ConsoleSignInAsync(user);
        string bystander = await _web.ConsoleSignInAsync(await _web.CreateUserAsync("ses-list-other"));
        string admin = await _web.AdminSessionAsync();

        JsonElement own = Assert.Single(Items(await _web.V1Async(HttpMethod.Get, "sessions", session: session)));
        Assert.Equal(user, own.GetProperty("user").GetString());
        Assert.Equal("local", own.GetProperty("method").GetString());
        Assert.True(own.GetProperty("current").GetBoolean());
        string id = own.GetProperty("id").GetString() ?? "";

        JsonElement[] everyone = Items(await _web.V1Async(HttpMethod.Get, "sessions", session: admin));
        JsonElement seen = Assert.Single(everyone, item => item.GetProperty("id").GetString() == id);
        Assert.False(seen.GetProperty("current").GetBoolean());

        (await _web.V1Async(HttpMethod.Delete, "sessions/" + id, session: bystander)).Expect(HttpStatusCode.NotFound);
        (await _web.V1Async(HttpMethod.Get, "me", session: session)).Expect(HttpStatusCode.OK);

        (await _web.V1Async(HttpMethod.Delete, "sessions/" + id, session: admin)).Expect(HttpStatusCode.NoContent);
        (await _web.V1Async(HttpMethod.Get, "me", session: session)).Expect(HttpStatusCode.Unauthorized);
        (await _web.V1Async(HttpMethod.Get, "me", session: admin)).Expect(HttpStatusCode.OK);
    }

    private Task<V1Reply> UseAsync(string token, string path) => _web.V1WithTokenAsync(HttpMethod.Get, path, token);

    private User UserNamed(string username) =>
        _web.AuthManager.GetUser(username) ?? throw new InvalidOperationException("No user " + username + ".");

    private UserSession StoredTokenOf(string username) =>
        _web.AuthManager.Sessions.Single(session => IsTokenOf(session, username));

    private static bool IsTokenOf(UserSession session, string username) =>
        (session.Type == UserSessionType.ScopedToken) && (session.User?.Username == username);

    private static StringContent? Json(string? body) =>
        body is null ? null : new StringContent(body, Encoding.UTF8, "application/json");

    private static JsonElement[] Items(V1Reply reply) =>
        [.. reply.Expect(HttpStatusCode.OK).Json.GetProperty("items").EnumerateArray()];

    private static void AssertForbidden(V1Reply reply, string section, string flag)
    {
        reply.Expect(HttpStatusCode.Forbidden, "forbidden");
        JsonElement required = reply.Json.GetProperty("required");
        Assert.Equal(section, required.GetProperty("section").GetString());
        Assert.Equal(flag, required.GetProperty("flag").GetString());
    }
}
