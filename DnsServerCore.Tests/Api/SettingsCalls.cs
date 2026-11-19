using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using DnsServerCore.Tests.Auth;
using Xunit;

namespace DnsServerCore.Tests.Api;

/// <summary>Reads and replaces a section under /api/v1/settings as the admin's console session.</summary>
internal static class SettingsCalls
{
    public static async Task<JsonElement> GetAsync(WebServiceHarness web, string section) =>
        (await web.V1Async(HttpMethod.Get, "settings/" + section, session: await web.AdminSessionAsync()))
            .Expect(HttpStatusCode.OK).Json;

    public static async Task<V1Reply> PutAsync(WebServiceHarness web, string section, object body) =>
        await web.V1Async(HttpMethod.Put, "settings/" + section, body, await web.AdminSessionAsync());

    /// <summary>Puts a body that must be refused, and returns the fields the 422 names.</summary>
    public static async Task<IReadOnlyList<string>> RefusedFieldsAsync(
        WebServiceHarness web,
        string section,
        object body
    )
    {
        V1Reply reply = (await PutAsync(web, section, body))
            .Expect(HttpStatusCode.UnprocessableEntity, "validation-failed");
        return [.. reply.Json.GetProperty("errors").EnumerateObject().Select(static field => field.Name)];
    }

    /// <summary>A GET body as a dictionary a test can change and send back as a PUT.</summary>
    public static Dictionary<string, object?> Editable(JsonElement body) =>
        JsonSerializer.Deserialize<Dictionary<string, object?>>(body.GetRawText())
        ?? throw new InvalidOperationException("The body isn't an object.");

    public static string[] Strings(JsonElement array) =>
        [.. array.EnumerateArray().Select(static item => item.GetString() ?? "")];

    /// <summary>Asserts a body changed nothing: the section reads the same as before.</summary>
    public static async Task AssertUnchangedAsync(WebServiceHarness web, string section, JsonElement before) =>
        Assert.Equal(before.GetRawText(), (await GetAsync(web, section)).GetRawText());
}
