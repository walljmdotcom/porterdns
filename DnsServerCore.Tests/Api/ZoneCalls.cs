using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using DnsServerCore.Auth;
using DnsServerCore.Tests.Auth;
using Xunit;

namespace DnsServerCore.Tests.Api;

/// <summary>Calls to /api/v1/zones, as the admin's console session unless a session is given.</summary>
internal static class ZoneCalls
{
    public static async Task<V1Reply> AsAdminAsync(
        WebServiceHarness web,
        HttpMethod method,
        string path,
        object? body = null
    ) =>
        await web.V1Async(method, path, body, await web.AdminSessionAsync());

    /// <summary>Creates a primary zone as the admin, which must succeed.</summary>
    public static async Task<JsonElement> CreatePrimaryAsync(WebServiceHarness web, string name) =>
        (await AsAdminAsync(web, HttpMethod.Post, "zones", new { name, type = "primary" }))
            .Expect(HttpStatusCode.Created).Json;

    /// <summary>Sends zone file text as the body, with the given media type.</summary>
    public static StringContent ZoneFile(string text, string mediaType = "text/dns") =>
        new(text, Encoding.UTF8, mediaType);

    /// <summary>A local user signed in to the console, holding <paramref name="flags"/> on the zones section.</summary>
    public static async Task<string> UserSessionAsync(WebServiceHarness web, string username, PermissionFlag flags)
    {
        await web.CreateUserAsync(username);
        web.AuthManager.SetPermission(PermissionSection.Zones, UserNamed(web, username), flags);
        return await web.ConsoleSignInAsync(username);
    }

    /// <summary>Grants a user flags on one zone.</summary>
    public static void GrantZone(WebServiceHarness web, string zone, string username, PermissionFlag flags) =>
        web.AuthManager.SetPermission(PermissionSection.Zones, zone, UserNamed(web, username), flags);

    public static User UserNamed(WebServiceHarness web, string username) =>
        web.AuthManager.GetUser(username) ?? throw new InvalidOperationException("No user " + username + ".");

    /// <summary>The fields a 422 names, in order.</summary>
    public static string[] RefusedFields(V1Reply reply) =>
        [.. reply.Expect(HttpStatusCode.UnprocessableEntity, "validation-failed").Json.GetProperty("errors")
            .EnumerateObject().Select(static field => field.Name).Order(StringComparer.Ordinal)];

    /// <summary>The messages a 422 gives for one field.</summary>
    public static string[] Messages(V1Reply reply, string field) =>
        [.. reply.Json.GetProperty("errors").GetProperty(field).EnumerateArray()
            .Select(static message => message.GetString() ?? "")];

    /// <summary>Asserts two JSON texts hold the same value, written in the same order.</summary>
    public static void AssertJson(string expected, JsonElement actual)
    {
        using JsonDocument document = JsonDocument.Parse(expected);
        Assert.Equal(JsonSerializer.Serialize(document.RootElement), JsonSerializer.Serialize(actual));
    }

    /// <summary>Asserts a 403 names the zones section, the flag, and the zone, or none for a section grant.</summary>
    public static void AssertForbidden(V1Reply reply, string flag, string? zone)
    {
        JsonElement required = reply.Expect(HttpStatusCode.Forbidden, "forbidden").Json.GetProperty("required");
        Assert.Equal("zones", required.GetProperty("section").GetString());
        Assert.Equal(flag, required.GetProperty("flag").GetString());
        Assert.Equal(zone, required.GetProperty("zone").GetString());
    }

    public static string[] Strings(JsonElement array) =>
        [.. array.EnumerateArray().Select(static item => item.GetString() ?? "")];

    public static IEnumerable<string> Names(JsonElement items) =>
        items.GetProperty("items").EnumerateArray().Select(static zone => zone.GetProperty("name").GetString() ?? "");
}
