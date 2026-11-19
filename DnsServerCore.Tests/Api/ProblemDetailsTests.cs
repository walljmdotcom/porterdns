using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using DnsServerCore.Tests.Auth;
using Xunit;

namespace DnsServerCore.Tests.Api;

/// <summary>Every /api/v1 error is RFC 9457 problem details with a stable code, and none carries internals.</summary>
public sealed class ProblemDetailsTests : IClassFixture<ProbedWebService>
{
    private readonly WebServiceHarness _web;

    public ProblemDetailsTests(ProbedWebService running)
    {
        _web = running.Harness;
    }

    [Theory]
    [InlineData("GET", "me", null, HttpStatusCode.Unauthorized, "unauthenticated")]
    [InlineData("POST", "auth/sign-out", null, HttpStatusCode.Unauthorized, "unauthenticated")]
    [InlineData("GET", "nothing-here", null, HttpStatusCode.NotFound, "not-found")]
    [InlineData("GET", "nothing-here/file.json", null, HttpStatusCode.NotFound, "not-found")]
    [InlineData("GET", "", null, HttpStatusCode.NotFound, "not-found")]
    [InlineData("DELETE", "nothing-here", null, HttpStatusCode.NotFound, "not-found")]
    [InlineData("POST", "auth/local", "{not json", HttpStatusCode.BadRequest, "bad-request")]
    [InlineData("POST", "auth/local", "null", HttpStatusCode.BadRequest, "bad-request")]
    [InlineData("POST", "auth/local", "[]", HttpStatusCode.BadRequest, "bad-request")]
    [InlineData("POST", "auth/local", """{"username": 5}""", HttpStatusCode.BadRequest, "bad-request")]
    [InlineData("POST", "auth/local", "{}", HttpStatusCode.UnprocessableEntity, "validation-failed")]
    [InlineData("GET", "probes/settings", null, HttpStatusCode.Unauthorized, "unauthenticated")]
    public async Task Errors_AreProblemDetails(
        string method,
        string path,
        string? json,
        HttpStatusCode status,
        string code
    )
    {
        StringContent? body = json is null ? null : new StringContent(json, null, "application/json");

        V1Reply reply = await _web.V1Async(new HttpMethod(method), path, body);

        reply.Expect(status, code);
        AssertProblemShape(reply);
    }

    [Fact]
    public async Task AFormBody_IsAnUnsupportedMediaType()
    {
        FormUrlEncodedContent form = new([KeyValuePair.Create("username", "admin")]);

        V1Reply reply = await _web.V1Async(HttpMethod.Post, "auth/local", form);

        reply.Expect(HttpStatusCode.UnsupportedMediaType, "unsupported-media-type");
        AssertProblemShape(reply);
    }

    [Fact]
    public async Task ValidationErrors_AreListedPerField()
    {
        V1Reply reply = await _web.V1Async(HttpMethod.Post, "auth/local", new { username = "", totp = "123456" });

        reply.Expect(HttpStatusCode.UnprocessableEntity, "validation-failed");
        JsonElement errors = reply.Json.GetProperty("errors");
        Assert.Equal(["password", "username"], errors.EnumerateObject().Select(static field => field.Name).Order());
        Assert.All(
            errors.EnumerateObject(),
            static field => Assert.NotEmpty(field.Value.EnumerateArray().Select(static message => message.GetString()))
        );
    }

    [Fact]
    public async Task AnUnhandledException_IsA500ThatSaysWhenButNotWhat()
    {
        DateTime before = DateTime.UtcNow.AddSeconds(-1);

        V1Reply reply = await _web.V1Async(HttpMethod.Get, "probes/throws");

        reply.Expect(HttpStatusCode.InternalServerError, "internal");
        AssertProblemShape(reply, "at");
        string raw = reply.Json.GetRawText();
        Assert.DoesNotContain(ProbedWebService.SecretMessage, raw, StringComparison.Ordinal);
        Assert.DoesNotContain("InvalidOperationException", raw, StringComparison.Ordinal);
        Assert.DoesNotContain("DnsServerCore", raw, StringComparison.Ordinal);

        string at = reply.Json.GetProperty("at").GetString() ?? "";
        Assert.Matches(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}\.\d{3}Z$", at);
        DateTime when = DateTime.Parse(at, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal);
        Assert.InRange(when, before, DateTime.UtcNow.AddSeconds(1));
    }

    /// <summary>The old API keeps its own error format, and passes /api/v1 by.</summary>
    [Fact]
    public async Task TheOldApi_KeepsItsOwnErrors()
    {
        ApiReply reply = await _web.CallAsync("/api/zones/list", null);

        Assert.Equal("invalid-token", reply.Status);
    }

    /// <summary>
    /// The standard fields are always present, followed by any the code adds, and the response is never cached.
    /// </summary>
    internal static void AssertProblemShape(V1Reply reply, params string[] extensions)
    {
        Assert.Equal("application/problem+json", reply.ContentType);
        Assert.Equal("no-store", reply.Header("Cache-Control"));

        JsonElement body = reply.Json;
        Assert.Equal(
            ["status", "code", "title", "detail", "errors", .. extensions],
            body.EnumerateObject().Select(static field => field.Name)
        );
        Assert.False(string.IsNullOrEmpty(body.GetProperty("title").GetString()));
        Assert.Equal(JsonValueKind.Null, body.GetProperty("detail").ValueKind);
        Assert.True(body.GetProperty("errors").ValueKind is JsonValueKind.Null or JsonValueKind.Object);
    }
}
