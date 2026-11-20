using System;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using DnsServerCore.Auth;
using DnsServerCore.Tests.Auth;
using Xunit;

namespace DnsServerCore.Tests.Api;

/// <summary>Every settings section but sign-in needs settings: view to read and settings: modify to replace.</summary>
public sealed class SettingsPermissionTests : IClassFixture<RunningWebService>
{
    public static readonly TheoryData<string> Sections =
        ["recursion", "cache", "server", "encrypted-dns", "rate-limiting", "tsig-keys", "console"];

    private readonly WebServiceHarness _web;

    public SettingsPermissionTests(RunningWebService running)
    {
        _web = running.Harness;
    }

    [Theory]
    [MemberData(nameof(Sections))]
    public async Task ViewReads_ButOnlyModifyReplaces(string section)
    {
        string viewer = await SessionWithAsync("viewer-" + section, PermissionFlag.View);
        string modifier = await SessionWithAsync("modifier-" + section, PermissionFlag.ViewModify);
        string nobody = await SessionWithAsync("nobody-" + section, PermissionFlag.None);
        string path = "settings/" + section;

        JsonElement body = (await _web.V1Async(HttpMethod.Get, path, session: viewer)).Expect(HttpStatusCode.OK).Json;
        string current = body.GetRawText();
        object sameBody = SettingsCalls.Editable(body);

        V1Reply refused = (await _web.V1Async(HttpMethod.Put, path, sameBody, viewer))
            .Expect(HttpStatusCode.Forbidden, "forbidden");
        JsonElement required = refused.Json.GetProperty("required");
        Assert.Equal("settings", required.GetProperty("section").GetString());
        Assert.Equal("modify", required.GetProperty("flag").GetString());

        (await _web.V1Async(HttpMethod.Get, path, session: nobody)).Expect(HttpStatusCode.Forbidden, "forbidden");
        (await _web.V1Async(HttpMethod.Put, path, sameBody, nobody)).Expect(HttpStatusCode.Forbidden, "forbidden");

        (await _web.V1Async(HttpMethod.Put, path, sameBody, modifier)).Expect(HttpStatusCode.OK);
        Assert.Equal(current, (await SettingsCalls.GetAsync(_web, section)).GetRawText());
    }

    [Fact]
    public async Task AToken_ReadsAndReplaces_WithinItsOwnFlags()
    {
        string admin = await _web.AdminSessionAsync();
        (string _, string viewToken) = await _web.CreateApiTokenAsync(
            admin,
            new { settings = WebServiceHarness.Flags(view: true) },
            "settings viewer"
        );
        (string _, string modifyToken) = await _web.CreateApiTokenAsync(
            admin,
            new { settings = WebServiceHarness.Flags(view: true, modify: true) },
            "settings editor"
        );

        JsonElement cache = (await _web.V1WithTokenAsync(HttpMethod.Get, "settings/cache", viewToken))
            .Expect(HttpStatusCode.OK).Json;
        object body = SettingsCalls.Editable(cache);

        (await _web.V1WithTokenAsync(HttpMethod.Put, "settings/cache", viewToken, body))
            .Expect(HttpStatusCode.Forbidden, "forbidden");
        (await _web.V1WithTokenAsync(HttpMethod.Put, "settings/cache", modifyToken, body)).Expect(HttpStatusCode.OK);
    }

    private async Task<string> SessionWithAsync(string username, PermissionFlag flags)
    {
        await _web.CreateUserAsync(username);
        User user = _web.AuthManager.GetUser(username) ?? throw new InvalidOperationException("No user.");
        if (flags != PermissionFlag.None)
            _web.AuthManager.SetPermission(PermissionSection.Settings, user, flags);

        return await _web.ConsoleSignInAsync(username);
    }
}
