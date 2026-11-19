using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using System.Threading.Tasks;
using DnsServerCore.Auth;
using DnsServerCore.Dns;
using DnsServerCore.Dns.Zones;
using DnsServerCore.Tests.EndToEnd;
using Microsoft.AspNetCore.Http;
using TechnitiumLibrary.IO;
using TechnitiumLibrary.Net;
using Xunit;

namespace DnsServerCore.Tests.Auth;

/// <summary>
/// The web service and its DNS server, started from a config folder that binds both to loopback ports
/// the OS picked, with plain HTTP and recursion off.
/// </summary>
/// <remarks>
/// The web service takes the client address from an X-Real-IP header sent from loopback. The server
/// counts failed logins per client address, so a test that fails logins on purpose sends its own.
/// </remarks>
internal sealed class WebServiceHarness : IAsyncDisposable
{
    public const string AdminPassword = "admin-test-password";
    public const string UserPassword = "user-test-password";

    private const string RealIpHeader = "X-Real-IP";
    private const int TlsPort = 53443;
    private const int StartAttempts = 5;

    private readonly ConfigFolder _folder;
    private readonly HttpClient _http;
    private string? _adminToken;

    private WebServiceHarness(ConfigFolder folder, DnsWebService webService, int httpPort)
    {
        _folder = folder;
        WebService = webService;
        _http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{httpPort}/") };
    }

    public DnsWebService WebService { get; }

    public Uri BaseAddress => _http.BaseAddress ?? throw new InvalidOperationException("No base address.");

    /// <summary>The web service's DNS server, which it keeps in a private field.</summary>
    public DnsServer DnsServer =>
        typeof(DnsWebService)
            .GetField("_dnsServer", BindingFlags.NonPublic | BindingFlags.Instance)
            ?.GetValue(WebService) as DnsServer
        ?? throw new InvalidOperationException("DnsWebService no longer has a _dnsServer field.");

    /// <param name="configureAuth">
    /// Changes the auth config before the web service reads it, such as its SSO settings.
    /// </param>
    public static async Task<WebServiceHarness> StartAsync(Action<AuthManager>? configureAuth = null)
    {
        for (int attempt = 1; ; attempt++)
        {
            ConfigFolder folder = new();
            int httpPort = LoopbackPorts.Free();
            await WriteConfigAsync(folder, httpPort, LoopbackPorts.Free(), configureAuth);

            DnsWebService webService = new(false, folder.Path);
            try
            {
                await webService.StartAsync(throwIfBindFails: true);
                return new WebServiceHarness(folder, webService, httpPort);
            }
            catch (Exception ex) when ((ex is IOException or SocketException) && (attempt < StartAttempts))
            {
                // Another socket took a picked port between the check and the bind.
                await webService.DisposeAsync();
                folder.Dispose();
            }
        }
    }

    /// <summary>Posts form parameters to an API path, with the token as a bearer token.</summary>
    public Task<ApiReply> CallAsync(string path, string? token, params (string Name, string Value)[] parameters) =>
        CallFromAsync(null, path, token, parameters);

    /// <summary><see cref="CallAsync"/>, as if from another client address.</summary>
    public async Task<ApiReply> CallFromAsync(
        IPAddress? client,
        string path,
        string? token,
        params (string Name, string Value)[] parameters
    )
    {
        using HttpRequestMessage request = new(HttpMethod.Post, path)
        {
            Content = new FormUrlEncodedContent(parameters.Select(static p => KeyValuePair.Create(p.Name, p.Value))),
        };

        if (token is not null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

        if (client is not null)
            request.Headers.Add(RealIpHeader, client.ToString());

        using HttpResponseMessage response = await _http.SendAsync(request, TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();

        string body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        using JsonDocument document = JsonDocument.Parse(body);
        return new ApiReply(document.RootElement.Clone());
    }

    public Task<ApiReply> LoginAsync(string username, string password, string? totp = null, IPAddress? client = null)
    {
        List<(string, string)> parameters = [("user", username), ("pass", password)];
        if (totp is not null)
            parameters.Add(("totp", totp));

        return CallFromAsync(client, "/api/user/login", null, [.. parameters]);
    }

    /// <summary>Signs in with <see cref="UserPassword"/> and returns the session token.</summary>
    public async Task<string> SignInAsync(string username) =>
        (await LoginAsync(username, UserPassword)).EnsureOk().Token;

    public async Task<string> AdminTokenAsync()
    {
        _adminToken ??= (await LoginAsync("admin", AdminPassword)).EnsureOk().Token;
        return _adminToken;
    }

    /// <summary>Creates a local user with <see cref="UserPassword"/>, as the admin.</summary>
    public async Task<string> CreateUserAsync(string username)
    {
        (await CallAsync(
            "/api/admin/users/create",
            await AdminTokenAsync(),
            ("user", username),
            ("pass", UserPassword)
        )).EnsureOk();

        return username;
    }

    public async Task<ApiReply> SetUserAsync(string username, params (string Name, string Value)[] parameters) =>
        await CallAsync("/api/admin/users/set", await AdminTokenAsync(), [("user", username), .. parameters]);

    public async Task<ApiReply> GetUserAsync(string username) =>
        await CallAsync("/api/admin/users/get", await AdminTokenAsync(), ("user", username));

    /// <summary>
    /// Runs the step the web service takes after its OIDC handler has validated a sign-in, with the
    /// given claims. That step is private to the web service and has no route of its own, so it is
    /// reached by reflection rather than through a real identity provider.
    /// </summary>
    public async Task<SsoOutcome> FinishSsoLoginAsync(params Claim[] claims)
    {
        DefaultHttpContext context = new();
        context.Connection.RemoteIpAddress = IPAddress.Loopback;
        context.Request.Headers.UserAgent = "porter-tests";

        ClaimsPrincipal principal = new(new ClaimsIdentity(claims, "oidc"));

        const BindingFlags Private = BindingFlags.NonPublic | BindingFlags.Instance;
        object authApi = typeof(DnsWebService).GetField("_authApi", Private)?.GetValue(WebService)
            ?? throw new InvalidOperationException("DnsWebService no longer has an _authApi field.");
        MethodInfo finish = authApi.GetType().GetMethod("SsoLoginFinalizeAsync")
            ?? throw new InvalidOperationException("The auth API no longer has SsoLoginFinalizeAsync.");

        if (finish.Invoke(authApi, [context, principal]) is not Task task)
            throw new InvalidOperationException("SsoLoginFinalizeAsync no longer returns a task.");

        await task;

        string? token = null;
        foreach (string? cookie in context.Response.Headers.SetCookie)
        {
            if (cookie is not null && cookie.StartsWith("token=", StringComparison.Ordinal))
                token = cookie[6..].Split(';')[0];
        }

        return new SsoOutcome(context.Response.Headers.Location.ToString(), token);
    }

    public async ValueTask DisposeAsync()
    {
        _http.Dispose();
        await WebService.DisposeAsync();
        _folder.Dispose();
    }

    private static async Task WriteConfigAsync(
        ConfigFolder folder,
        int httpPort,
        int dnsPort,
        Action<AuthManager>? configureAuth
    )
    {
        await using (LogManager log = new(false, folder.Path))
        {
            // A default auth config takes the admin password from the environment when one is set there.
            using (AuthManager auth = new(folder.Path, log))
            {
                User admin = auth.GetUser("admin") ?? throw new InvalidOperationException("No default admin.");
                admin.ChangePassword(AdminPassword);
                configureAuth?.Invoke(auth);
                auth.SaveConfigFile(immediately: true);
            }

            string dohwww = folder.PathOf("dohwww");
            Directory.CreateDirectory(dohwww);

            IPEndPoint dnsEndPoint = new(IPAddress.Loopback, dnsPort);
            DnsServer server = new(folder.Path, dohwww, [dnsEndPoint], log, "porter-auth");
            server.Recursion = DnsServerRecursion.Deny;
            server.SaveConfigFile(immediately: true);
            await server.DisposeAsync();
        }

        await using FileStream stream = File.Create(folder.PathOf("webservice.config"));
        await using BinaryWriter writer = new(stream);
        writer.Write("WC"u8);
        writer.Write((byte)4); // version
        writer.Write(httpPort);
        writer.Write(TlsPort);
        writer.Write((byte)1);
        IPAddress.Loopback.WriteTo(writer);
        writer.Write(false); // HTTP unix socket
        stream.WriteShortString("");
        writer.Write(false); // TLS unix socket
        stream.WriteShortString("");
        writer.Write(false); // TLS
        writer.Write(false); // HTTP/3
        writer.Write(false); // HTTP to TLS redirect
        writer.Write(false); // self-signed certificate
        AuthZoneInfo.WriteNetworkACLTo([NetworkAccessControl.Parse("127.0.0.0/8")], writer); // reverse proxies
        stream.WriteShortString(""); // certificate path
        stream.WriteShortString(""); // certificate password
        stream.WriteShortString(RealIpHeader);
        stream.WriteShortString("'none'"); // CSP frame ancestors
    }
}

/// <summary>
/// An API response. Most endpoints put their data under "response", and sign-in endpoints put it at
/// the top.
/// </summary>
internal readonly record struct ApiReply(JsonElement Root)
{
    public string Status => Root.GetProperty("status").GetString() ?? "";

    public string? ErrorMessage =>
        Root.TryGetProperty("errorMessage", out JsonElement message) ? message.GetString() : null;

    public JsonElement Response => Root.GetProperty("response");

    public string Token => Root.GetProperty("token").GetString() ?? throw new InvalidOperationException("Null token.");

    public ApiReply EnsureOk()
    {
        Assert.True(Status == "ok", Root.GetRawText());
        return this;
    }

    /// <summary>Asserts an "error" status with this message.</summary>
    public void AssertError(string message)
    {
        Assert.True(Status == "error", Root.GetRawText());
        Assert.Equal(message, ErrorMessage);
    }

    public override string ToString() => Root.GetRawText();
}

/// <summary>Where an SSO sign-in redirected the browser, and the session token cookie it set, if any.</summary>
internal readonly record struct SsoOutcome(string Location, string? Token)
{
    private const string ErrorPrefix = "/#error=";

    public string? Error =>
        Location.StartsWith(ErrorPrefix, StringComparison.Ordinal)
            ? Uri.UnescapeDataString(Location[ErrorPrefix.Length..])
            : null;
}

/// <summary>A running web service shared by the tests in one class.</summary>
public sealed class RunningWebService : IAsyncLifetime
{
    private WebServiceHarness? _harness;

    internal WebServiceHarness Harness => _harness ?? throw new InvalidOperationException("Not initialized.");

    public async ValueTask InitializeAsync()
    {
        _harness = await WebServiceHarness.StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        if (_harness is not null)
            await _harness.DisposeAsync();
    }
}
