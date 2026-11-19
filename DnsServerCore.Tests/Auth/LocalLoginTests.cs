using System.Globalization;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using Xunit;

namespace DnsServerCore.Tests.Auth;

/// <summary>
/// Sign-in with a local password over the web service's HTTP API. Each failed sign-in takes the
/// server a second to answer.
/// </summary>
public sealed class LocalLoginTests : IClassFixture<RunningWebService>
{
    private const string BlockedMessage = "Max limit of 5 attempts exceeded. Access blocked for 300 seconds.";
    private const string DisabledMessage = "User account is disabled. Please contact your administrator.";

    private readonly WebServiceHarness _web;

    public LocalLoginTests(RunningWebService running)
    {
        _web = running.Harness;
    }

    [Fact]
    public async Task RightPassword_StartsASession()
    {
        string user = await _web.CreateUserAsync("login-right");

        ApiReply login = (await _web.LoginAsync(user, WebServiceHarness.UserPassword)).EnsureOk();

        Assert.Equal(user, login.Root.GetProperty("username").GetString());
        Assert.Equal("Local", login.Root.GetProperty("type").GetString());
        Assert.False(login.Root.GetProperty("totpEnabled").GetBoolean());
        Assert.Matches("^[0-9a-f]{64}$", login.Token);

        ApiReply session = (await _web.CallAsync("/api/user/session/get", login.Token)).EnsureOk();
        Assert.Equal(user, session.Root.GetProperty("username").GetString());
    }

    [Fact]
    public async Task Username_IgnoresCase()
    {
        string user = await _web.CreateUserAsync("login-case");

        ApiReply login = (await _web.LoginAsync("LOGIN-Case", WebServiceHarness.UserPassword)).EnsureOk();

        Assert.Equal(user, login.Root.GetProperty("username").GetString());
    }

    [Fact]
    public async Task WrongPassword_IsRefused()
    {
        string user = await _web.CreateUserAsync("login-wrong");

        ApiReply login = await _web.LoginAsync(user, "not-the-password", client: Client(1));

        login.AssertError("Invalid username or password for user: login-wrong");
        Assert.False(login.Root.TryGetProperty("token", out _));
    }

    [Fact]
    public async Task UnknownUser_GetsTheSameAnswerAsAWrongPassword()
    {
        ApiReply login = await _web.LoginAsync("login-nobody", "anything", client: Client(2));

        login.AssertError("Invalid username or password for user: login-nobody");
    }

    [Fact]
    public async Task DisabledUser_IsToldSoOnlyWithTheRightPassword()
    {
        string user = await _web.CreateUserAsync("login-disabled");
        (await _web.SetUserAsync(user, ("disabled", "true"))).EnsureOk();

        ApiReply right = await _web.LoginAsync(user, WebServiceHarness.UserPassword, client: Client(3));
        ApiReply wrong = await _web.LoginAsync(user, "not-the-password", client: Client(3));

        right.AssertError(DisabledMessage);
        wrong.AssertError("Invalid username or password for user: login-disabled");
    }

    [Fact]
    public async Task FiveFailures_BlockTheClientAddress_EvenForTheRightPassword()
    {
        string user = await _web.CreateUserAsync("login-blocked");
        IPAddress client = Client(4);

        ApiReply[] failures = await FailAsync(user, client, 5);
        ApiReply blocked = await _web.LoginAsync(user, WebServiceHarness.UserPassword, client: client);
        ApiReply elsewhere = await _web.LoginAsync(user, WebServiceHarness.UserPassword, client: Client(5));

        Assert.All(failures, static reply => reply.AssertError("Invalid username or password for user: login-blocked"));
        blocked.AssertError(BlockedMessage);
        elsewhere.EnsureOk();
    }

    [Fact]
    public async Task FailuresFromOneAddress_CountAcrossUsers()
    {
        string user = await _web.CreateUserAsync("login-shared-address");
        IPAddress client = Client(6);

        await Task.WhenAll(
            _web.LoginAsync("login-nobody-1", "x", client: client),
            _web.LoginAsync("login-nobody-2", "x", client: client),
            _web.LoginAsync("login-nobody-3", "x", client: client),
            _web.LoginAsync("login-nobody-4", "x", client: client),
            _web.LoginAsync("login-nobody-5", "x", client: client)
        );
        ApiReply blocked = await _web.LoginAsync(user, WebServiceHarness.UserPassword, client: client);

        blocked.AssertError(BlockedMessage);
    }

    [Fact]
    public async Task ASuccessfulLogin_ResetsTheFailureCount()
    {
        string user = await _web.CreateUserAsync("login-reset");
        IPAddress client = Client(7);

        await FailAsync(user, client, 4);
        (await _web.LoginAsync(user, WebServiceHarness.UserPassword, client: client)).EnsureOk();
        await FailAsync(user, client, 4);

        (await _web.LoginAsync(user, WebServiceHarness.UserPassword, client: client)).EnsureOk();
    }

    private static IPAddress Client(int host) =>
        IPAddress.Parse("198.51.100." + host.ToString(CultureInfo.InvariantCulture));

    private Task<ApiReply[]> FailAsync(string user, IPAddress client, int count) =>
        Task.WhenAll(Enumerable.Range(0, count).Select(_ => _web.LoginAsync(user, "not-the-password", client: client)));
}
