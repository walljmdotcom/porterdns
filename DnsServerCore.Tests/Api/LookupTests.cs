using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using DnsServerCore.Auth;
using DnsServerCore.Blocking;
using DnsServerCore.Dns;
using DnsServerCore.Tests.Auth;
using DnsServerCore.Tests.EndToEnd;
using TechnitiumLibrary.Net.Dns;
using TechnitiumLibrary.Net.Dns.ResourceRecords;
using Xunit;

namespace DnsServerCore.Tests.Api;

/// <summary>
/// The web service with its DNS server forwarding to a <see cref="FakeUpstream"/> and recursing for everyone, so a
/// lookup against this server can reach the upstream and fill the cache.
/// </summary>
public sealed class ForwardingWebService : IAsyncLifetime
{
    private WebServiceHarness? _harness;
    private FakeUpstream? _upstream;

    internal WebServiceHarness Harness => _harness ?? throw new InvalidOperationException("Not initialized.");

    internal FakeUpstream Upstream => _upstream ?? throw new InvalidOperationException("Not initialized.");

    public async ValueTask InitializeAsync()
    {
        _harness = await WebServiceHarness.StartAsync();
        _upstream = new FakeUpstream();

        DnsServer dns = _harness.DnsServer;
        dns.Forwarders = [new NameServerAddress(_upstream.EndPoint, DnsTransportProtocol.Udp)];
        dns.Recursion = DnsServerRecursion.Allow;
        dns.DnssecValidation = false;
        dns.ClientTimeout = 10000;
    }

    public async ValueTask DisposeAsync()
    {
        if (_harness is not null)
            await _harness.DisposeAsync();

        if (_upstream is not null)
            await _upstream.DisposeAsync();
    }
}

/// <summary>
/// /api/v1/lookup: this server answering as it would answer the caller, with or without blocking, and other servers
/// asked over UDP and TCP once their address passes the checks a request made on the caller's behalf needs.
/// </summary>
public sealed class LookupTests : IClassFixture<ForwardingWebService>
{
    private const string Zone = "lookup.test";

    private readonly WebServiceHarness _web;
    private readonly FakeUpstream _upstream;

    public LookupTests(ForwardingWebService running)
    {
        _web = running.Harness;
        _upstream = running.Upstream;

        if (_web.DnsServer.AuthZoneManager.GetAuthZoneInfo(Zone) is null)
        {
            _web.DnsServer.AuthZoneManager.CreatePrimaryZone(Zone);
            DnsARecordData data = new(IPAddress.Parse("192.0.2.10"));
            _web.DnsServer.AuthZoneManager.SetRecord(
                Zone,
                new DnsResourceRecord("www." + Zone, DnsResourceRecordType.A, DnsClass.IN, 300, data)
            );
        }
    }

    private IPEndPoint DnsEndPoint => _web.DnsServer.LocalEndPoints[0];

    [Fact]
    public async Task ThisServer_AnswersFromItsZone_WithEverySection()
    {
        JsonElement body = (await LookupAsync(("name", "WWW." + Zone + "."))).Expect(HttpStatusCode.OK).Json;

        Assert.Equal(
            [
                "name", "type", "class", "rcode", "flags", "elapsedMs", "server", "protocol", "dnssecStatus", "how",
                "answer", "authority", "additional", "text",
            ],
            body.EnumerateObject().Select(static field => field.Name)
        );
        Assert.Equal("www." + Zone, body.GetProperty("name").GetString());
        Assert.Equal("A", body.GetProperty("type").GetString());
        Assert.Equal("IN", body.GetProperty("class").GetString());
        Assert.Equal("noError", body.GetProperty("rcode").GetString());
        Assert.Equal("this", body.GetProperty("server").GetString());
        Assert.Equal("udp", body.GetProperty("protocol").GetString());
        Assert.Equal("disabled", body.GetProperty("dnssecStatus").GetString());
        Assert.Equal("local", body.GetProperty("how").GetProperty("source").GetString());
        string[] flags = Strings(body.GetProperty("flags"));
        Assert.Contains("qr", flags);
        Assert.Contains("aa", flags);
        Assert.True(body.GetProperty("elapsedMs").GetInt64() >= 0);

        JsonElement answer = Assert.Single(body.GetProperty("answer").EnumerateArray());
        Assert.Equal("www." + Zone, answer.GetProperty("name").GetString());
        Assert.Equal("A", answer.GetProperty("type").GetString());
        Assert.Equal("IN", answer.GetProperty("class").GetString());
        Assert.Equal(300u, answer.GetProperty("ttl").GetUInt32());
        Assert.Equal("192.0.2.10", answer.GetProperty("data").GetString());
        Assert.All(
            body.GetProperty("additional").EnumerateArray(),
            static record => Assert.NotEqual("OPT", record.GetProperty("type").GetString())
        );

        string text = body.GetProperty("text").GetString() ?? "";
        Assert.Contains("status: NOERROR", text, StringComparison.Ordinal);
        string answerLine = ";; ANSWER SECTION:\nwww." + Zone + ".\t300\tIN\tA\t192.0.2.10\n";
        Assert.Contains(answerLine, text, StringComparison.Ordinal);
        Assert.Contains(";; SERVER: this server (UDP)", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ThisServer_OverTcp_AndForAnAddressAskedAsPtr()
    {
        JsonElement tcp = (await LookupAsync(("name", "www." + Zone), ("protocol", "tcp")))
            .Expect(HttpStatusCode.OK).Json;
        Assert.Equal("tcp", tcp.GetProperty("protocol").GetString());
        Assert.Single(tcp.GetProperty("answer").EnumerateArray());

        JsonElement ptr = (await LookupAsync(("name", "192.0.2.10"), ("type", "ptr"))).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("10.2.0.192.in-addr.arpa", ptr.GetProperty("name").GetString());
        Assert.Equal("PTR", ptr.GetProperty("type").GetString());
    }

    [Fact]
    public async Task ThisServer_ResolvesThroughItsForwarder_ThenFromTheCache()
    {
        _upstream.SetAddress("fresh.forwarded.example", "198.51.100.7", 600);

        JsonElement first = (await LookupAsync(("name", "fresh.forwarded.example"))).Expect(HttpStatusCode.OK).Json;
        JsonElement second = (await LookupAsync(("name", "fresh.forwarded.example"))).Expect(HttpStatusCode.OK).Json;

        Assert.Equal("forwarder", first.GetProperty("how").GetProperty("source").GetString());
        Assert.Equal("198.51.100.7", first.GetProperty("answer")[0].GetProperty("data").GetString());
        Assert.Equal("cache", second.GetProperty("how").GetProperty("source").GetString());
        Assert.Equal(1, _upstream.QueriesFor("fresh.forwarded.example"));
    }

    [Fact]
    public async Task ThisServer_BlocksWhatItBlocks_UnlessAskedToBypassBlocking()
    {
        const string Blocked = "blocked.lookup-blocking.example";
        _upstream.SetAddress(Blocked, "198.51.100.9");
        BlockingManager blocking = Assert.IsType<BlockingManager>(_web.DnsServer.Blocking);
        await blocking.AddRuleAsync(BlockingAction.Block, BlockingRuleKind.Domain, Blocked, null, null, null);

        JsonElement blocked = (await LookupAsync(("name", Blocked))).Expect(HttpStatusCode.OK).Json;
        JsonElement bypassed = (await LookupAsync(("name", Blocked), ("server", "thisUnblocked")))
            .Expect(HttpStatusCode.OK).Json;

        Assert.Equal("blocked", blocked.GetProperty("how").GetProperty("source").GetString());
        Assert.DoesNotContain(
            blocked.GetProperty("answer").EnumerateArray(),
            static record => record.GetProperty("data").GetString() == "198.51.100.9"
        );
        Assert.Equal("thisUnblocked", bypassed.GetProperty("server").GetString());
        Assert.Equal("forwarder", bypassed.GetProperty("how").GetProperty("source").GetString());
        Assert.Equal("198.51.100.9", bypassed.GetProperty("answer")[0].GetProperty("data").GetString());

        // The bypass covers only that lookup.
        JsonElement again = (await LookupAsync(("name", Blocked))).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("blocked", again.GetProperty("how").GetProperty("source").GetString());
    }

    [Fact]
    public async Task AnotherServer_OverUdp_IsAskedDirectly()
    {
        _upstream.SetAddress("direct.upstream.example", "203.0.113.5");
        string server = "127.0.0.1:" + _upstream.EndPoint.Port;

        JsonElement body = (await LookupAsync(("name", "direct.upstream.example"), ("server", server)))
            .Expect(HttpStatusCode.OK).Json;

        Assert.Equal(server, body.GetProperty("server").GetString());
        Assert.Equal(JsonValueKind.Null, body.GetProperty("how").ValueKind);
        Assert.Equal("203.0.113.5", body.GetProperty("answer")[0].GetProperty("data").GetString());
        Assert.Equal(1, _upstream.QueriesFor("direct.upstream.example"));
    }

    [Fact]
    public async Task AnotherServer_OverTcp_GetsTheAnswerWithItsAuthorityFlag()
    {
        string server = "127.0.0.1:" + DnsEndPoint.Port;

        JsonElement body = (await LookupAsync(("name", "www." + Zone), ("server", server), ("protocol", "tcp")))
            .Expect(HttpStatusCode.OK).Json;

        Assert.Equal("tcp", body.GetProperty("protocol").GetString());
        Assert.Contains("aa", Strings(body.GetProperty("flags")));
        Assert.Equal("192.0.2.10", body.GetProperty("answer")[0].GetProperty("data").GetString());
        Assert.Contains("(TCP)", body.GetProperty("text").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnotherServer_NamedByHost_IsResolvedThroughThisServer()
    {
        string server = "localhost:" + DnsEndPoint.Port;

        JsonElement body = (await LookupAsync(("name", "www." + Zone), ("server", server)))
            .Expect(HttpStatusCode.OK).Json;

        Assert.Equal("192.0.2.10", body.GetProperty("answer")[0].GetProperty("data").GetString());
    }

    [Fact]
    public async Task AClientSubnet_IsAccepted_AndAMalformedOneIsNot()
    {
        _upstream.SetAddress("subnet.upstream.example", "203.0.113.6");
        string server = "127.0.0.1:" + _upstream.EndPoint.Port;

        (await LookupAsync(("name", "subnet.upstream.example"), ("server", server), ("ecs", "192.168.1.0/24")))
            .Expect(HttpStatusCode.OK);
        (await LookupAsync(("name", "subnet.upstream.example"), ("ecs", "192.168.1.0/24"))).Expect(HttpStatusCode.OK);
        AssertInvalid(await LookupAsync(("name", "x.test"), ("ecs", "not-a-network")), "ecs");
    }

    public static TheoryData<string, string> UnaskableServers() => new()
    {
        { "0.0.0.0", "udp" },
        { "[::]:53", "udp" },
        { "0.1.2.3", "udp" },
        { "224.0.0.251", "udp" },
        { "[ff02::fb]", "udp" },
        { "255.255.255.255", "udp" },
        { "240.0.0.1", "udp" },
        { "169.254.169.254", "udp" },
        { "[fe80::1]", "tcp" },
        { "not a server:x", "udp" },
        { "not a server!", "udp" },
        { "bad_name!.example", "tls" },
        { "[::1", "udp" },
        { "   ", "udp" },
        { "http://127.0.0.1:8053/dns-query", "https" },
        { "h3://127.0.0.1/dns-query", "https" },
        { "unresolvable.invalid", "udp" },
    };

    [Theory]
    [MemberData(nameof(UnaskableServers))]
    public async Task AServerNoResolverCanBeAt_IsRefused(string server, string protocol)
    {
        AssertInvalid(
            await LookupAsync(("name", "example.test"), ("server", server), ("protocol", protocol)),
            "server"
        );
    }

    public static TheoryData<string, string> WebPorts() => new()
    {
        { "127.0.0.1:{port}", "udp" },
        { "127.0.0.1:{port}", "tcp" },
        { "localhost:{port}", "tcp" },
        { "[::1]:{port}", "tcp" },
        { "https://127.0.0.1:{port}/api/v1/me", "https" },
        { "https://localhost:{port}/dns-query", "https" },
        { "127.0.0.1:{port}", "https" },
        { "127.0.0.1:{tls}", "tls" },
        { "127.0.0.1:{tls}", "quic" },
    };

    [Theory]
    [MemberData(nameof(WebPorts))]
    public async Task ThisHostsWebUiPorts_CantBeAsked_OverAnyProtocol(string template, string protocol)
    {
        int httpPort = _web.BaseAddress.Port;
        string server = template.Replace("{port}", httpPort.ToString(), StringComparison.Ordinal)
            .Replace("{tls}", "53443", StringComparison.Ordinal);

        V1Reply reply = await LookupAsync(("name", "example.test"), ("server", server), ("protocol", protocol));

        AssertInvalid(reply, "server");
        string? message = reply.Json.GetProperty("errors").GetProperty("server")[0].GetString();
        Assert.Contains("web UI", message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AServerThatRefusesTheConnection_IsALookupFailure()
    {
        string server = "127.0.0.1:" + LoopbackPorts.Free();

        V1Reply tcp = await LookupAsync(("name", "example.test"), ("server", server), ("protocol", "tcp"));
        V1Reply https = await LookupAsync(
            ("name", "example.test"),
            ("server", "https://" + server + "/dns-query"),
            ("protocol", "https")
        );

        tcp.Expect(HttpStatusCode.BadGateway, "lookup-failed");
        https.Expect(HttpStatusCode.BadGateway, "lookup-failed");
        Assert.Equal(JsonValueKind.Null, tcp.Json.GetProperty("errors").ValueKind);
    }

    [Fact]
    public async Task AnHttpsServerThatIsntTls_IsALookupFailure_NotAnError()
    {
        using TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        Task closer = Task.Run(
            async () =>
            {
                using TcpClient client = await listener.AcceptTcpClientAsync(cancellationToken);
                await client.GetStream().WriteAsync("HTTP/1.1 200 OK\r\n\r\n"u8.ToArray(), cancellationToken);
            },
            cancellationToken
        );

        V1Reply reply = await LookupAsync(
            ("name", "example.test"),
            ("server", $"https://127.0.0.1:{port}/dns-query"),
            ("protocol", "https")
        );

        reply.Expect(HttpStatusCode.BadGateway, "lookup-failed");
        await closer;
    }

    public static TheoryData<string, string, string> BadQuestions() => new()
    {
        { "", "A", "name" },
        { "bad..name", "A", "name" },
        { "has space.test", "A", "name" },
        { "   ", "A", "name" },
        { "x.test", "BOGUS", "type" },
        { "x.test", "1", "type" },
        { "x.test", "A,AAAA", "type" },
        { "x.test", "AXFR", "type" },
        { "x.test", "IXFR", "type" },
        { "x.test", "OPT", "type" },
        { "x.test", "TSIG", "type" },
    };

    [Theory]
    [MemberData(nameof(BadQuestions))]
    public async Task ABadQuestion_IsAValidationFailure_OnItsField(string name, string type, string field)
    {
        AssertInvalid(await LookupAsync(("name", name), ("type", type)), field);
    }

    [Theory]
    [InlineData("class", "XX", "class")]
    [InlineData("protocol", "smtp", "protocol")]
    [InlineData("protocol", "UDP", "protocol")]
    [InlineData("dnssec", "yes", "dnssec")]
    public async Task ABadOption_IsAValidationFailure_OnItsField(string parameter, string value, string field)
    {
        AssertInvalid(await LookupAsync(("name", "x.test"), (parameter, value)), field);
    }

    [Theory]
    [InlineData("this", "tls")]
    [InlineData("this", "https")]
    [InlineData("thisUnblocked", "quic")]
    public async Task ThisServer_IsAskedOnlyOverUdpOrTcp(string server, string protocol)
    {
        AssertInvalid(await LookupAsync(("name", "x.test"), ("server", server), ("protocol", protocol)), "protocol");
    }

    [Fact]
    public async Task DnssecOverHttps_IsRefused_SinceItCantBeValidated()
    {
        V1Reply reply = await LookupAsync(
            ("name", "x.test"),
            ("server", "https://dns.example.test/dns-query"),
            ("protocol", "https"),
            ("dnssec", "true")
        );

        AssertInvalid(reply, "dnssec");
    }

    [Fact]
    public async Task OtherTypesAndClasses_AreAskedAsGiven()
    {
        JsonElement chaos = (await LookupAsync(("name", "version.bind"), ("type", "txt"), ("class", "ch")))
            .Expect(HttpStatusCode.OK).Json;
        JsonElement numbered = (await LookupAsync(("name", "www." + Zone), ("type", "TYPE65400")))
            .Expect(HttpStatusCode.OK).Json;

        Assert.Equal("CH", chaos.GetProperty("class").GetString());
        Assert.Equal("TXT", chaos.GetProperty("type").GetString());
        Assert.Equal("TYPE65400", numbered.GetProperty("type").GetString());
        Assert.Empty(numbered.GetProperty("answer").EnumerateArray());
    }

    [Fact]
    public async Task AskingAsADevice_AndRepeatingAParameter_AreBadRequests()
    {
        (await LookupAsync(("name", "x.test"), ("device", "d1"))).Expect(HttpStatusCode.BadRequest, "bad-request");
        (await LookupAsync(("name", "x.test"), ("type", "A"), ("type", "AAAA")))
            .Expect(HttpStatusCode.BadRequest, "bad-request");
    }

    [Fact]
    public async Task ViewAsksThisServer_ButAnotherServerNeedsModify()
    {
        string user = await _web.CreateUserAsync("lookup-viewer");
        string session = await _web.WebSignInAsync(user);
        string server = "127.0.0.1:" + _upstream.EndPoint.Port;

        (await LookupAsync(session, ("name", "www." + Zone))).Expect(HttpStatusCode.OK);
        (await LookupAsync(session, ("name", "www." + Zone), ("server", "thisUnblocked"))).Expect(HttpStatusCode.OK);
        AssertForbidden(await LookupAsync(session, ("name", "www." + Zone), ("server", server)), "modify");

        // The permission is checked before the address, so a viewer learns nothing about which ones are refused.
        AssertForbidden(await LookupAsync(session, ("name", "x.test"), ("server", "0.0.0.0")), "modify");

        User holder = _web.AuthManager.GetUser(user) ?? throw new InvalidOperationException("No user.");
        _web.AuthManager.SetPermission(PermissionSection.DnsClient, holder, PermissionFlag.ViewModify);
        (await LookupAsync(session, ("name", "x.test"), ("server", server))).Expect(HttpStatusCode.OK);

        (_, string blind) = await _web.CreateApiTokenAsync(session, new { });
        AssertForbidden(await _web.V1WithTokenAsync(HttpMethod.Get, "lookup?name=x.test", blind), "view");
        (await _web.V1Async(HttpMethod.Get, "lookup?name=x.test"))
            .Expect(HttpStatusCode.Unauthorized, "unauthenticated");
    }

    private async Task<V1Reply> LookupAsync(params (string Name, string Value)[] parameters) =>
        await LookupAsync(await _web.AdminSessionAsync(), parameters);

    private Task<V1Reply> LookupAsync(string session, params (string Name, string Value)[] parameters) =>
        _web.V1Async(HttpMethod.Get, "lookup?" + QueryString(parameters), session: session);

    internal static string QueryString((string Name, string Value)[] parameters) =>
        string.Join("&", parameters.Select(static p => p.Name + "=" + Uri.EscapeDataString(p.Value)));

    internal static string[] Strings(JsonElement array) =>
        [.. array.EnumerateArray().Select(static item => item.GetString() ?? "")];

    private static void AssertInvalid(V1Reply reply, string field)
    {
        reply.Expect(HttpStatusCode.UnprocessableEntity, "validation-failed");
        Assert.True(reply.Json.GetProperty("errors").TryGetProperty(field, out _), reply.ToString());
    }

    private static void AssertForbidden(V1Reply reply, string flag)
    {
        reply.Expect(HttpStatusCode.Forbidden, "forbidden");
        JsonElement required = reply.Json.GetProperty("required");
        Assert.Equal("dnsClient", required.GetProperty("section").GetString());
        Assert.Equal(flag, required.GetProperty("flag").GetString());
    }
}
