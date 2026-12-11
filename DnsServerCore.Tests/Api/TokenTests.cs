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
/// /api/v1 tokens: made from a web UI session with their own permission set, sent as bearer tokens, and holding at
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
        string session = await _web.WebSignInAsync(user);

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
        string session = await _web.WebSignInAsync(user);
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
    [InlineData("""{"name":"x","permissions":{"weather":{"view":true}}}""", "permissions.weather")]
    [InlineData("""{"name":"","permissions":{}}""", "name")]
    [InlineData("""{"name":"x"}""", "permissions")]
    [InlineData("""{"name":"x","permissions":{},"expiresAt":"2001-01-01T00:00:00.000Z"}""", "expiresAt")]
    public async Task ABadRequest_NamesTheField(string body, string field)
    {
        string session = await _web.WebSignInAsync(await _web.CreateUserAsync("tok-bad-" + field.Length));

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
        string session = await _web.WebSignInAsync(user);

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
        string session = await _web.WebSignInAsync(user);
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
        string session = await _web.WebSignInAsync(user);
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
        string session = await _web.WebSignInAsync(await _web.CreateUserAsync("tok-not-query"));
        (_, string secret) = await _web.CreateApiTokenAsync(session, DashboardView);

        (await _web.V1Async(HttpMethod.Get, "metrics?token=" + secret)).Expect(HttpStatusCode.Unauthorized);
        (await _web.V1Async(HttpMethod.Get, "metrics", session: secret)).Expect(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task WithACookieAndAToken_TheTokenWins()
    {
        string session = await _web.WebSignInAsync(await _web.CreateUserAsync("tok-wins"));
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
        string session = await _web.WebSignInAsync(await _web.CreateUserAsync("tok-revoke"));
        string other = await _web.WebSignInAsync(await _web.CreateUserAsync("tok-revoke-other"));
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
        string session = await _web.WebSignInAsync(await _web.CreateUserAsync("tok-list"));
        string otherSession = await _web.WebSignInAsync(await _web.CreateUserAsync("tok-list-other"));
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
        string session = await _web.WebSignInAsync(user);
        string bystander = await _web.WebSignInAsync(await _web.CreateUserAsync("ses-list-other"));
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

    [Fact]
    public async Task Sessions_AUserMaySignOutTheirOtherSession()
    {
        string user = await _web.CreateUserAsync("ses-own-other");
        string current = await _web.WebSignInAsync(user);
        string other = await _web.WebSignInAsync(user);

        JsonElement[] own = Items(await _web.V1Async(HttpMethod.Get, "sessions", session: current));
        JsonElement listed = Assert.Single(own, static item => !item.GetProperty("current").GetBoolean());
        string id = listed.GetProperty("id").GetString() ?? "";

        (await _web.V1Async(HttpMethod.Delete, "sessions/" + id, session: current)).Expect(HttpStatusCode.NoContent);

        (await _web.V1Async(HttpMethod.Get, "me", session: other)).Expect(HttpStatusCode.Unauthorized);
        (await _web.V1Async(HttpMethod.Get, "me", session: current)).Expect(HttpStatusCode.OK);
    }

    /// <summary>
    /// The token starts as "orig", holding dashboard: view and expiring at <see cref="StartExpiry"/>; its maker also
    /// holds logs: view. Each row is a patch and what the token holds after it.
    /// </summary>
    [Theory]
    [InlineData(1, """{}""", "orig", true, false, StartExpiry)]
    [InlineData(2, """{"name":"  renamed  "}""", "renamed", true, false, StartExpiry)]
    [InlineData(3, """{"permissions":{"logs":{"view":true}}}""", "orig", true, true, StartExpiry)]
    [InlineData(4, """{"permissions":{"dashboard":null}}""", "orig", false, false, StartExpiry)]
    [InlineData(
        5,
        """{"permissions":{"dashboard":{"view":false},"logs":{"view":true}}}""",
        "orig",
        false,
        true,
        StartExpiry
    )]
    [InlineData(6, """{"permissions":{"dashboard":{"modify":null},"logs":{}}}""", "orig", true, false, StartExpiry)]
    [InlineData(7, """{"expiresAt":"2099-01-02T03:04:05.678Z"}""", "orig", true, false, NewExpiry)]
    [InlineData(8, """{"expiresAt":"2099-01-02T05:04:05.678+02:00"}""", "orig", true, false, NewExpiry)]
    [InlineData(9, """{"expiresAt":null}""", "orig", true, false, null)]
    [InlineData(
        10,
        """{"name":"all","permissions":{"logs":{"view":true}},"expiresAt":"2099-01-02T03:04:05.678Z"}""",
        "all",
        true,
        true,
        NewExpiry
    )]
    [InlineData(
        11,
        """{"name":"cleared","expiresAt":null,"permissions":{"dashboard":null}}""",
        "cleared",
        false,
        false,
        null
    )]
    public async Task Editing_ChangesOnlyTheFieldsSent(
        int run,
        string patch,
        string name,
        bool dashboard,
        bool logs,
        string? expiresAt
    )
    {
        string user = await _web.CreateUserAsync("tok-edit-" + run.ToString(CultureInfo.InvariantCulture));
        _web.AuthManager.SetPermission(PermissionSection.Logs, UserNamed(user), PermissionFlag.View);
        string session = await _web.WebSignInAsync(user);
        string id = await CreateOrigAsync(session);

        V1Reply reply = await PatchAsync(id, patch, session);

        JsonElement edited = reply.Expect(HttpStatusCode.OK).Json;
        Assert.False(edited.TryGetProperty("token", out _));
        JsonElement listed = Assert.Single(Items(await _web.V1Async(HttpMethod.Get, "tokens", session: session)));

        foreach (JsonElement record in (ReadOnlySpan<JsonElement>)[edited, listed])
        {
            Assert.Equal(id, record.GetProperty("id").GetString());
            Assert.Equal(name, record.GetProperty("name").GetString());
            Assert.Equal(dashboard, Holds(record, "dashboard", "view"));
            Assert.Equal(logs, Holds(record, "logs", "view"));
            Assert.False(Holds(record, "dashboard", "modify"));
            Assert.Equal(expiresAt, record.GetProperty("expiresAt").GetString());
        }
    }

    /// <summary>A caller edits their own token with a session alone, and anyone's with administration modify.</summary>
    [Theory]
    [InlineData(1, true, (int)PermissionFlag.None, HttpStatusCode.OK)]
    [InlineData(2, false, (int)PermissionFlag.None, HttpStatusCode.NotFound)]
    [InlineData(3, false, (int)PermissionFlag.View, HttpStatusCode.NotFound)]
    [InlineData(4, false, (int)(PermissionFlag.View | PermissionFlag.Delete), HttpStatusCode.NotFound)]
    [InlineData(5, false, (int)PermissionFlag.ViewModify, HttpStatusCode.OK)]
    [InlineData(6, false, (int)PermissionFlag.Modify, HttpStatusCode.OK)]
    public async Task Editing_YourOwnNeedsASession_AndSomeoneElsesNeedsAdministrationModify(
        int run,
        bool own,
        int editorFlags,
        HttpStatusCode expected
    )
    {
        string suffix = run.ToString(CultureInfo.InvariantCulture);
        string maker = await _web.CreateUserAsync("tok-edit-maker-" + suffix);
        string makerSession = await _web.WebSignInAsync(maker);
        string id = await CreateOrigAsync(makerSession);

        string editorSession = makerSession;
        if (!own)
        {
            string editor = await _web.CreateUserAsync("tok-edit-editor-" + suffix);
            if (editorFlags != 0)
            {
                _web.AuthManager.SetPermission(
                    PermissionSection.Administration,
                    UserNamed(editor),
                    (PermissionFlag)editorFlags
                );
            }

            editorSession = await _web.WebSignInAsync(editor);
        }

        V1Reply reply = await PatchAsync(id, """{"name":"edited"}""", editorSession);

        if (expected == HttpStatusCode.OK)
            Assert.Equal("edited", reply.Expect(HttpStatusCode.OK).Json.GetProperty("name").GetString());
        else
            reply.Expect(expected, "not-found");

        string stored = expected == HttpStatusCode.OK ? "edited" : "orig";
        Assert.Equal(stored, StoredTokenOf(maker).TokenName);
    }

    [Fact]
    public async Task Editing_FromAToken_IsForbidden_EvenItsOwn()
    {
        string session = await _web.AdminSessionAsync();
        (string id, string token) = await _web.CreateApiTokenAsync(
            session,
            new { administration = WebServiceHarness.Flags(true, true, true) },
            "admin edit from token"
        );

        V1Reply reply = await _web.V1WithTokenAsync(HttpMethod.Patch, "tokens/" + id, token, Json("""{"name":"x"}"""));

        reply.Expect(HttpStatusCode.Forbidden, "forbidden");
        Assert.Equal(JsonValueKind.Null, reply.Json.GetProperty("required").ValueKind);
        Assert.Contains(_web.AuthManager.Sessions, s => s.TokenName == "admin edit from token");
    }

    [Theory]
    [InlineData("unknown")]
    [InlineData("revoked")]
    [InlineData("expired")]
    public async Task Editing_ATokenThatIsntLive_IsNotFound(string state)
    {
        string user = await _web.CreateUserAsync("tok-edit-gone-" + state);
        string session = await _web.WebSignInAsync(user);
        string id = await CreateOrigAsync(session);

        switch (state)
        {
            case "unknown":
                id = new string('0', 32);
                break;

            case "revoked":
                (await _web.V1Async(HttpMethod.Delete, "tokens/" + id, session: session))
                    .Expect(HttpStatusCode.NoContent);
                break;

            case "expired":
                UserSession token = StoredTokenOf(user);
                _web.AuthManager.EditScopedToken(
                    token,
                    UserNamed(user),
                    token.TokenName,
                    token.TokenPermissions,
                    DateTime.UtcNow.AddMinutes(-1)
                );
                break;
        }

        (await PatchAsync(id, """{"name":"back"}""", session)).Expect(HttpStatusCode.NotFound, "not-found");
        (await PatchAsync(id, """{"name":"back"}""", await _web.AdminSessionAsync()))
            .Expect(HttpStatusCode.NotFound, "not-found");
    }

    /// <summary>
    /// The maker holds dashboard: view and logs: view through their own grant, and nothing on settings. The token
    /// starts as "orig" with dashboard: view.
    /// </summary>
    [Theory]
    [InlineData(1, """{"permissions":{"weather":{"view":true}}}""", "permissions.weather")]
    [InlineData(2, """{"permissions":{"settings":{"view":true}}}""", "permissions.settings")]
    [InlineData(3, """{"permissions":{"dashboard":{"modify":true}}}""", "permissions.dashboard")]
    [InlineData(4, """{"permissions":{"logs":{"view":true,"delete":true}}}""", "permissions.logs")]
    [InlineData(5, """{"permissions":{"dashboard":{"view":"yes"}}}""", "permissions.dashboard")]
    [InlineData(6, """{"permissions":{"dashboard":true}}""", "permissions.dashboard")]
    [InlineData(7, """{"permissions":null}""", "permissions")]
    [InlineData(8, """{"permissions":[]}""", "permissions")]
    [InlineData(9, """{"expiresAt":"2001-01-01T00:00:00.000Z"}""", "expiresAt")]
    [InlineData(10, """{"expiresAt":"tomorrow"}""", "expiresAt")]
    [InlineData(11, """{"expiresAt":5}""", "expiresAt")]
    [InlineData(12, """{"name":""}""", "name")]
    [InlineData(13, """{"name":"   "}""", "name")]
    [InlineData(14, """{"name":null}""", "name")]
    [InlineData(15, """{"name":7}""", "name")]
    [InlineData(16, """{"name":"ok","permissions":{"settings":{"view":true}}}""", "permissions.settings")]
    [InlineData(
        17,
        """{"name":"ok","permissions":{"logs":{"view":true}},"expiresAt":"2001-01-01T00:00:00.000Z"}""",
        "expiresAt"
    )]
    public async Task ABadEdit_NamesTheField_AndChangesNothing(int run, string patch, string field)
    {
        string user = await _web.CreateUserAsync("tok-edit-bad-" + run.ToString(CultureInfo.InvariantCulture));
        _web.AuthManager.SetPermission(PermissionSection.Logs, UserNamed(user), PermissionFlag.View);
        string session = await _web.WebSignInAsync(user);
        string id = await CreateOrigAsync(session);

        V1Reply reply = await PatchAsync(id, patch, session);

        reply.Expect(HttpStatusCode.UnprocessableEntity, "validation-failed");
        Assert.True(reply.Json.GetProperty("errors").TryGetProperty(field, out _), reply.ToString());

        UserSession stored = StoredTokenOf(user);
        Assert.Equal("orig", stored.TokenName);
        Assert.Equal(DateTime.Parse(StartExpiry, CultureInfo.InvariantCulture).ToUniversalTime(), stored.ExpiresAt);
        KeyValuePair<PermissionSection, PermissionFlag> only = Assert.Single(stored.TokenPermissions);
        Assert.Equal(PermissionSection.Dashboard, only.Key);
        Assert.Equal(PermissionFlag.View, only.Value);
    }

    /// <summary>
    /// An edit reaches the token's very next request, narrowing or widening it, and the token still holds only what
    /// its maker holds too. The secret doesn't change.
    /// </summary>
    [Fact]
    public async Task AnEdit_AppliesToTheTokensNextRequest_StillCappedByItsMaker()
    {
        string user = await _web.CreateUserAsync("tok-edit-applies");
        User maker = UserNamed(user);
        _web.AuthManager.SetPermission(PermissionSection.Administration, maker, PermissionFlag.View);
        string session = await _web.WebSignInAsync(user);
        string admin = await _web.AdminSessionAsync();
        (string id, string token) = await _web.CreateApiTokenAsync(session, DashboardView);

        AssertForbidden(await UseAsync(token, "users"), "administration", "view");

        (await PatchAsync(id, """{"permissions":{"administration":{"view":true}}}""", session))
            .Expect(HttpStatusCode.OK);
        (await UseAsync(token, "users")).Expect(HttpStatusCode.OK);
        (await UseAsync(token, "metrics")).Expect(HttpStatusCode.OK);

        (await PatchAsync(id, """{"permissions":{"dashboard":null}}""", session)).Expect(HttpStatusCode.OK);
        AssertForbidden(await UseAsync(token, "metrics"), "dashboard", "view");
        (await UseAsync(token, "users")).Expect(HttpStatusCode.OK);

        // The admin holds settings: view and the maker doesn't, so the admin may add it, but the token can't use it.
        (await PatchAsync(id, """{"permissions":{"settings":{"view":true}}}""", admin)).Expect(HttpStatusCode.OK);
        AssertForbidden(await UseAsync(token, "settings/cache"), "settings", "view");

        // The maker may keep a flag the token holds that they lack, but not add another.
        (await PatchAsync(id, """{"name":"kept","permissions":{"settings":{"view":true}}}""", session))
            .Expect(HttpStatusCode.OK);
        (await PatchAsync(id, """{"permissions":{"settings":{"modify":true}}}""", session))
            .Expect(HttpStatusCode.UnprocessableEntity, "validation-failed");

        _web.AuthManager.SetPermission(PermissionSection.Settings, maker, PermissionFlag.View);
        (await UseAsync(token, "settings/cache")).Expect(HttpStatusCode.OK);

        _web.AuthManager.RemovePermission(PermissionSection.Administration, maker);
        AssertForbidden(await UseAsync(token, "users"), "administration", "view");
    }

    private const string StartExpiry = "2098-06-07T08:09:10.123Z";
    private const string NewExpiry = "2099-01-02T03:04:05.678Z";

    /// <summary>Makes the token the edit tests start from, and returns its ID.</summary>
    private async Task<string> CreateOrigAsync(string session)
    {
        V1Reply created = await _web.V1Async(
            HttpMethod.Post,
            "tokens",
            new { name = "orig", permissions = DashboardView, expiresAt = StartExpiry },
            session
        );

        return created.Expect(HttpStatusCode.Created).Json.GetProperty("id").GetString()
            ?? throw new InvalidOperationException("No token ID.");
    }

    private Task<V1Reply> PatchAsync(string id, string body, string session) =>
        _web.V1Async(HttpMethod.Patch, "tokens/" + id, Json(body), session);

    private static bool Holds(JsonElement token, string section, string flag) =>
        token.GetProperty("permissions").GetProperty(section).GetProperty(flag).GetBoolean();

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
