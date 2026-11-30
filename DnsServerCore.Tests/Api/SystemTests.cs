using System;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Tasks;
using DnsServerCore.Tests.Auth;
using Xunit;

namespace DnsServerCore.Tests.Api;

/// <summary>/api/v1/system: what is running, for any caller and no one else.</summary>
public sealed class SystemTests : IClassFixture<RunningWebService>
{
    private readonly WebServiceHarness _web;

    public SystemTests(RunningWebService running)
    {
        _web = running.Harness;
    }

    [Fact]
    public async Task AnyCaller_ReadsWhatIsRunning()
    {
        string session = await _web.WebSignInAsync(await _web.CreateUserAsync("system-reader"));

        V1Reply reply = await _web.V1Async(HttpMethod.Get, "system", session: session);

        JsonElement body = reply.Expect(HttpStatusCode.OK).Json;
        Assert.Equal("porter-auth", body.GetProperty("serverName").GetString());
        Version? assemblyVersion = _web.WebService.GetType().Assembly.GetName().Version;
        Assert.NotNull(assemblyVersion);
        Assert.Equal(assemblyVersion.ToString(3), body.GetProperty("version").GetString());
        Assert.Equal("15.6.2", body.GetProperty("upstreamVersion").GetString());
        Assert.False(string.IsNullOrEmpty(body.GetProperty("securityCheckedThrough").GetString()));
        Assert.Equal(RuntimeInformation.FrameworkDescription, body.GetProperty("runtime").GetString());
        Assert.Equal(_web.WebService.ConfigFolder, body.GetProperty("configFolder").GetString());
        Assert.True(body.GetProperty("startedAt").GetDateTime() <= DateTime.UtcNow);
        Assert.True(body.TryGetProperty("commit", out JsonElement commit));
        Assert.True(commit.ValueKind is JsonValueKind.String or JsonValueKind.Null);
        bool container = Environment.GetEnvironmentVariable("DOTNET_RUNNING_IN_CONTAINER") == "true";
        Assert.Equal(container, body.GetProperty("container").GetBoolean());

        (_, string token) = await _web.CreateApiTokenAsync(session, new { });
        (await _web.V1WithTokenAsync(HttpMethod.Get, "system", token)).Expect(HttpStatusCode.OK);
    }

    [Fact]
    public async Task NoCaller_IsUnauthenticated()
    {
        (await _web.V1Async(HttpMethod.Get, "system")).Expect(HttpStatusCode.Unauthorized, "unauthenticated");
    }
}
