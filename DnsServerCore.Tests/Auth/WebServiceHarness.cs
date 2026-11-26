using System;
using System.Collections.Concurrent;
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
using DnsServerCore.Api;
using DnsServerCore.Auth;
using DnsServerCore.Devices;
using DnsServerCore.Dns;
using DnsServerCore.Tests.Blocking;
using DnsServerCore.Tests.Devices;
using DnsServerCore.Tests.Dhcp;
using DnsServerCore.Dns.Zones;
using DnsServerCore.Tests.EndToEnd;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using TechnitiumLibrary.IO;
using TechnitiumLibrary.Net;
using TechnitiumLibrary.Security.OTP;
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
    public const string WebCookie = "__Host-porter-session";

    private const string RealIpHeader = "X-Real-IP";
    private const int TlsPort = 53443;
    private const int StartAttempts = 5;

    private readonly ConfigFolder _folder;
    private readonly HttpClient _http;
    private string? _adminSession;

    private readonly Func<DnsWebService> _create;

    private WebServiceHarness(ConfigFolder folder, DnsWebService webService, int httpPort, Func<DnsWebService> create)
    {
        _folder = folder;
        _create = create;
        WebService = webService;

        // Cookies and redirects are handled by hand, so tests see each Set-Cookie and Location as sent.
        _http = new HttpClient(new SocketsHttpHandler { UseCookies = false, AllowAutoRedirect = false })
        {
            BaseAddress = new Uri($"http://127.0.0.1:{httpPort}/"),
        };
    }

    public DnsWebService WebService { get; private set; }

    /// <summary>
    /// Disposes the service and starts a new one on the same folder, as the host program does when a restore asks
    /// for a restart. Sessions and tokens made before are forgotten here, since the new service may not hold them.
    /// </summary>
    public async Task RestartAsync()
    {
        await WebService.DisposeAsync();
        WebService = _create();
        await WebService.StartAsync(throwIfBindFails: true);
        _adminSession = null;
    }

    public Uri BaseAddress => _http.BaseAddress ?? throw new InvalidOperationException("No base address.");

    /// <summary>The scheme, host, and port a browser on the web UI sends as its Origin.</summary>
    public string Origin => BaseAddress.GetLeftPart(UriPartial.Authority);

    /// <summary>The web service's DNS server, which it keeps in a private field.</summary>
    public DnsServer DnsServer => DnsServerOf(WebService);

    /// <summary>A web service's DNS server, which it keeps in a private field.</summary>
    internal static DnsServer DnsServerOf(DnsWebService webService) =>
        typeof(DnsWebService)
            .GetField("_dnsServer", BindingFlags.NonPublic | BindingFlags.Instance)
            ?.GetValue(webService) as DnsServer
        ?? throw new InvalidOperationException("DnsWebService no longer has a _dnsServer field.");

    /// <summary>Every endpoint the web service routes to, from its web application, which it keeps in a private field.
    /// </summary>
    public IReadOnlyList<Endpoint> Endpoints =>
        (typeof(DnsWebService)
            .GetField("_webService", BindingFlags.NonPublic | BindingFlags.Instance)
            ?.GetValue(WebService) as WebApplication
        ?? throw new InvalidOperationException("DnsWebService no longer has a _webService field."))
        .Services.GetRequiredService<EndpointDataSource>()
        .Endpoints;

    /// <summary>The web service's users, groups, grants, and sessions, which it keeps in a private field.</summary>
    public AuthManager AuthManager =>
        typeof(DnsWebService)
            .GetField("_authManager", BindingFlags.NonPublic | BindingFlags.Instance)
            ?.GetValue(WebService) as AuthManager
        ?? throw new InvalidOperationException("DnsWebService no longer has an _authManager field.");

    /// <param name="configureAuth">
    /// Changes the auth data in porter.db before the web service reads it, such as its SSO settings.
    /// </param>
    /// <param name="configureApi">Adds endpoints to the /api/v1 group, behind the group's filters.</param>
    /// <param name="arp">The ARP table the device registry reads; empty when null.</param>
    /// <param name="vendorHttp">What vendor registry downloads reach; every request fails when null.</param>
    /// <param name="dhcpNetwork">The interfaces DHCP scopes turn on against; none when null.</param>
    /// <param name="blockLists">What each block list URL serves; every URL answers 404 when null.</param>
    /// <param name="lokiHttp">What pushes of the server log reach; a Loki that takes them all when null.</param>
    /// <param name="forwarderProbe">How a forwarder's health is checked; every forwarder answers when null.</param>
    /// <param name="clock">The clock whose zone sets the server's day; the system's when null.</param>
    public static async Task<WebServiceHarness> StartAsync(
        Action<AuthManager>? configureAuth = null,
        Action<RouteGroupBuilder>? configureApi = null,
        FakeArpSource? arp = null,
        VendorHttpHandlerFactory? vendorHttp = null,
        FakeDhcpNetwork? dhcpNetwork = null,
        ConcurrentDictionary<string, string>? blockLists = null,
        Func<HttpMessageHandler>? lokiHttp = null,
        ForwarderProbe? forwarderProbe = null,
        TimeProvider? clock = null
    )
    {
        for (int attempt = 1; ; attempt++)
        {
            ConfigFolder folder = new();
            int httpPort = LoopbackPorts.Free();
            await WriteConfigAsync(folder, httpPort, LoopbackPorts.Free(), configureAuth);

            DnsWebService create() =>
                new DnsWebService(false, folder.Path)
                {
                    ConfigureApiV1 = configureApi,
                    ArpSource = arp ?? new FakeArpSource(),
                    VendorRegistryHttpHandler = vendorHttp ?? FakeIeee.Unreachable,
                    BlockListHttpHandler = () => new FakeWeb(blockLists ?? new ConcurrentDictionary<string, string>()),
                    DhcpNetwork = dhcpNetwork ?? new FakeDhcpNetwork(),
                    LokiHttpHandler = lokiHttp ?? (static () => new History.FakeLoki()),
                    ForwarderProbe = forwarderProbe ?? (static (_, _) => Task.CompletedTask),
                    Clock = clock ?? TimeProvider.System,
                };

            DnsWebService webService = create();
            try
            {
                await webService.StartAsync(throwIfBindFails: true);
                return new WebServiceHarness(folder, webService, httpPort, create);
            }
            catch (Exception ex) when ((ex is IOException or SocketException) && (attempt < StartAttempts))
            {
                // Another socket took a picked port between the check and the bind.
                await webService.DisposeAsync();
                folder.Dispose();
            }
        }
    }

    /// <summary>Creates a local user with <see cref="UserPassword"/>, as the admin.</summary>
    public async Task<string> CreateUserAsync(string username)
    {
        V1Reply reply = await V1Async(
            HttpMethod.Post,
            "users",
            new { username, password = UserPassword },
            await AdminSessionAsync()
        );
        reply.Expect(HttpStatusCode.Created);

        return username;
    }

    /// <summary>Changes a user through PATCH /api/v1/users/{username}, as the admin.</summary>
    public async Task<V1Reply> PatchUserAsync(string username, object changes) =>
        await V1Async(HttpMethod.Patch, "users/" + username, changes, await AdminSessionAsync());

    /// <summary>
    /// Turns on two-factor sign-in for a local user and returns the shared secret. The secret is set directly rather
    /// than confirmed with a code, so no code is used up and the test may sign in with any code near now.
    /// </summary>
    public string EnableTwoFactor(string username)
    {
        User user = AuthManager.GetUser(username) ?? throw new InvalidOperationException("No user " + username + ".");
        AuthenticatorKeyUri keyUri = AuthenticatorKeyUri.Generate("porter-tests", user.Username);
        user.ReplaceTOTP(keyUri);
        return keyUri.Secret;
    }

    /// <summary>Sets who single sign-on lets in, and the Keycloak groups that map to local groups.</summary>
    public void ConfigureSso(
        bool allowSignup,
        bool onlyMappedUsers,
        params (string KeycloakGroup, string Group)[] groupMap
    )
    {
        AuthManager.SsoAllowSignup = allowSignup;
        AuthManager.SsoAllowSignupOnlyForMappedUsers = onlyMappedUsers;
        AuthManager.SsoGroupMap = groupMap.ToDictionary(
            static entry => entry.KeycloakGroup,
            static entry => entry.Group,
            StringComparer.Ordinal
        );
    }

    /// <summary>
    /// Runs the step the web service takes after its OIDC handler has validated a sign-in, with the given claims,
    /// rather than going through a real identity provider. A sign-in that succeeds returns to the web UI's first page.
    /// </summary>
    public Task<SsoOutcome> FinishSsoLoginAsync(params Claim[] claims) => FinishSsoLoginAsync(null, claims);

    /// <summary><see cref="FinishSsoLoginAsync(Claim[])"/> for a sign-in that returns to a web UI path.</summary>
    public async Task<SsoOutcome> FinishSsoLoginAsync(string? returnPath, params Claim[] claims)
    {
        DefaultHttpContext context = new();
        context.Connection.RemoteIpAddress = IPAddress.Loopback;
        context.Request.Headers.UserAgent = "porter-tests";

        ClaimsPrincipal principal = new(new ClaimsIdentity(claims, "oidc"));
        IPEndPoint client = new(IPAddress.Loopback, 0);
        SsoSignIn signIn = new(AuthManager, ((IApiHost)WebService).Log, _ => client);

        await signIn.FinishAsync(context, principal, returnPath);

        const string CookiePrefix = WebCookie + "=";
        string? session = null;
        foreach (string? cookie in context.Response.Headers.SetCookie)
        {
            if (cookie is not null && cookie.StartsWith(CookiePrefix, StringComparison.Ordinal))
                session = cookie[CookiePrefix.Length..].Split(';')[0];
        }

        return new SsoOutcome(context.Response.Headers.Location.ToString(), session);
    }

    /// <summary>
    /// Signs a local user in to the web UI through /api/v1/auth/local and returns the session cookie's value.
    /// </summary>
    public async Task<string> WebSignInAsync(string username, string password = UserPassword, string? totp = null)
    {
        V1Reply reply = await V1Async(HttpMethod.Post, "auth/local", new { username, password, totp });
        Assert.True(reply.Status == HttpStatusCode.NoContent, reply.ToString());
        return reply.SessionCookie ?? throw new InvalidOperationException("Sign-in set no session cookie.");
    }

    /// <summary>
    /// Sends a request to /api/v1 as the web UI in a browser would: with the web UI's Origin, and the session
    /// cookie when one is given. A body that isn't <see cref="HttpContent"/> is sent as JSON.
    /// </summary>
    /// <param name="configure">Changes the request last, such as its Origin, Host, or forwarded headers.</param>
    public async Task<V1Reply> V1Async(
        HttpMethod method,
        string path,
        object? body = null,
        string? session = null,
        IPAddress? client = null,
        Action<HttpRequestMessage>? configure = null
    )
    {
        using HttpRequestMessage request = new(method, "api/v1/" + path);
        request.Headers.Add("Origin", Origin);

        request.Content = body switch
        {
            null => null,
            HttpContent content => content,
            _ => new StringContent(JsonSerializer.Serialize(body, JsonSerializerOptions.Web), null, "application/json"),
        };

        if (session is not null)
            request.Headers.Add("Cookie", WebCookie + "=" + session);

        if (client is not null)
            request.Headers.Add(RealIpHeader, client.ToString());

        configure?.Invoke(request);

        using HttpResponseMessage response = await _http.SendAsync(request, TestContext.Current.CancellationToken);
        return await V1Reply.ReadAsync(response);
    }

    /// <summary>Sends a request outside /api/v1, such as for a web UI page, with no cookie or Origin.</summary>
    public async Task<PageReply> PageAsync(HttpMethod method, string path)
    {
        using HttpRequestMessage request = new(method, path);
        using HttpResponseMessage response = await _http.SendAsync(request, TestContext.Current.CancellationToken);
        return await PageReply.ReadAsync(response);
    }

    /// <summary>The admin's web UI session, signed in once per harness.</summary>
    public async Task<string> AdminSessionAsync()
    {
        _adminSession ??= await WebSignInAsync("admin", AdminPassword);
        return _adminSession;
    }

    /// <summary>
    /// Sends a request to /api/v1 as a script would: with the token as a bearer token, and no Origin or cookie.
    /// </summary>
    public Task<V1Reply> V1WithTokenAsync(HttpMethod method, string path, string token, object? body = null) =>
        V1Async(
            method,
            path,
            body,
            configure: request =>
            {
                request.Headers.Remove("Origin");
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            }
        );

    /// <summary>
    /// Makes an /api/v1 token from a web UI session. <paramref name="permissions"/> maps section names to
    /// <c>{ view, modify, delete }</c>.
    /// </summary>
    /// <returns>The token's ID and its secret.</returns>
    public async Task<(string Id, string Secret)> CreateApiTokenAsync(
        string session,
        object permissions,
        string name = "test token"
    )
    {
        V1Reply reply = await V1Async(
            HttpMethod.Post,
            "tokens",
            new { name, permissions, expiresAt = (string?)null },
            session
        );
        reply.Expect(HttpStatusCode.Created);

        return (
            reply.Json.GetProperty("id").GetString() ?? throw new InvalidOperationException("No token ID."),
            reply.Json.GetProperty("token").GetString() ?? throw new InvalidOperationException("No token.")
        );
    }

    /// <summary>A section's flags in the shape /api/v1 sends them.</summary>
    public static object Flags(bool view, bool modify = false, bool delete = false) => new { view, modify, delete };

    public async ValueTask DisposeAsync()
    {
        _http.Dispose();
        await WebService.DisposeAsync();
        _folder.Dispose();
    }

    /// <summary>
    /// Writes the config <see cref="StartAsync"/> starts from: loopback ports, plain HTTP, no recursion. Auth goes
    /// into porter.db, and the settings into upstream's dns.config and webservice.config, which the first start
    /// imports.
    /// </summary>
    internal static async Task WriteConfigAsync(
        ConfigFolder folder,
        int httpPort,
        int dnsPort,
        Action<AuthManager>? configureAuth
    )
    {
        await using (LogManager log = new(false, folder.Path))
        {
            // The default admin takes its password from the environment when one is set there.
            await using (AuthManager auth = await AuthStore.OpenAsync(folder, log))
            {
                User admin = auth.GetUser("admin") ?? throw new InvalidOperationException("No default admin.");
                admin.ChangePassword(AdminPassword);
                configureAuth?.Invoke(auth);
                await auth.SaveAsync();
            }

            string dohwww = folder.PathOf("dohwww");
            Directory.CreateDirectory(dohwww);

            IPEndPoint dnsEndPoint = new(IPAddress.Loopback, dnsPort);
            DnsServer server = new(folder.Path, dohwww, [dnsEndPoint], log, "porter-auth");
            server.Recursion = DnsServerRecursion.Deny;
            await using (FileStream dnsConfig = File.Create(folder.PathOf("dns.config")))
                server.WriteBackupTo(dnsConfig);

            await server.DisposeAsync();
        }

        WriteWebServiceConfig(folder, httpPort, certificatePath: "", certificatePassword: "", selfSigned: false);
    }

    /// <summary>
    /// Writes an upstream webservice.config: loopback on <paramref name="httpPort"/>, plain HTTP, and the certificate
    /// HTTPS would present, a file or a self-signed one.
    /// </summary>
    internal static void WriteWebServiceConfig(
        ConfigFolder folder,
        int httpPort,
        string certificatePath,
        string certificatePassword,
        bool selfSigned
    )
    {
        using FileStream stream = File.Create(folder.PathOf("webservice.config"));
        using BinaryWriter writer = new(stream);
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
        writer.Write(selfSigned);
        AuthZoneInfo.WriteNetworkACLTo([NetworkAccessControl.Parse("127.0.0.0/8")], writer); // reverse proxies
        stream.WriteShortString(certificatePath);
        stream.WriteShortString(certificatePassword);
        stream.WriteShortString(RealIpHeader);
        stream.WriteShortString("'none'"); // CSP frame ancestors
    }
}

/// <summary>Where an SSO sign-in redirected the browser, and the web UI session cookie it set, if any.</summary>
internal readonly record struct SsoOutcome(string Location, string? Token)
{
    private const string ErrorMarker = "#error=";

    public string? Error
    {
        get
        {
            int marker = Location.IndexOf(ErrorMarker, StringComparison.Ordinal);
            return marker < 0 ? null : Uri.UnescapeDataString(Location[(marker + ErrorMarker.Length)..]);
        }
    }
}

/// <summary>An /api/v1 response: status, headers, Set-Cookie lines, and the JSON body when there is one.</summary>
internal sealed record V1Reply(
    HttpStatusCode Status,
    string? ContentType,
    IReadOnlyDictionary<string, string[]> Headers,
    IReadOnlyList<string> SetCookies,
    JsonElement? Body
)
{
    public static async Task<V1Reply> ReadAsync(HttpResponseMessage response)
    {
        Dictionary<string, string[]> headers = new(StringComparer.OrdinalIgnoreCase);
        foreach (KeyValuePair<string, IEnumerable<string>> header in response.Headers.Concat(response.Content.Headers))
            headers[header.Key] = [.. header.Value];

        string text = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        bool json = response.Content.Headers.ContentType?.MediaType?.Contains("json", StringComparison.Ordinal) ?? true;
        JsonElement? body = null;
        if ((text.Length > 0) && json)
        {
            using JsonDocument document = JsonDocument.Parse(text);
            body = document.RootElement.Clone();
        }

        return new V1Reply(
            response.StatusCode,
            response.Content.Headers.ContentType?.ToString(),
            headers,
            headers.TryGetValue("Set-Cookie", out string[]? cookies) ? cookies : [],
            body
        );
    }

    public JsonElement Json => Body ?? throw new InvalidOperationException("The response has no body.");

    /// <summary>The problem code of an error response.</summary>
    public string? Code => Json.GetProperty("code").GetString();

    /// <summary>The Set-Cookie line for the web UI session cookie, if the response set or cleared it.</summary>
    public string? SessionSetCookie =>
        SetCookies.LastOrDefault(static cookie =>
            cookie.StartsWith(WebServiceHarness.WebCookie + "=", StringComparison.Ordinal)
        );

    /// <summary>The session cookie's new value, or null when the response didn't set one or cleared it.</summary>
    public string? SessionCookie
    {
        get
        {
            string? line = SessionSetCookie;
            if (line is null)
                return null;

            string value = line[(WebServiceHarness.WebCookie.Length + 1)..].Split(';')[0];
            return value.Length == 0 ? null : value;
        }
    }

    public string? Header(string name) => Headers.TryGetValue(name, out string[]? values) ? values[0] : null;

    /// <summary>Asserts the status and, for an error, the problem code and that its status field matches.</summary>
    public V1Reply Expect(HttpStatusCode status, string? code = null)
    {
        Assert.True(Status == status, ToString());

        if (code is not null)
        {
            Assert.Equal(code, Code);
            Assert.Equal((int)status, Json.GetProperty("status").GetInt32());
        }

        return this;
    }

    public override string ToString() => $"{(int)Status} {Body?.GetRawText()}";
}

/// <summary>A response outside /api/v1: status, headers, and the body as text.</summary>
internal sealed record PageReply(HttpStatusCode Status, IReadOnlyDictionary<string, string[]> Headers, string Body)
{
    public static async Task<PageReply> ReadAsync(HttpResponseMessage response)
    {
        Dictionary<string, string[]> headers = new(StringComparer.OrdinalIgnoreCase);
        foreach (KeyValuePair<string, IEnumerable<string>> header in response.Headers.Concat(response.Content.Headers))
            headers[header.Key] = [.. header.Value];

        string body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        return new PageReply(response.StatusCode, headers, body);
    }

    public string? Header(string name) => Headers.TryGetValue(name, out string[]? values) ? values[0] : null;

    public override string ToString() => $"{(int)Status} {Body}";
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
