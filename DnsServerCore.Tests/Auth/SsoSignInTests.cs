using System.Linq;
using System.Net;
using System.Security.Claims;
using System.Text.Json;
using System.Threading.Tasks;
using Xunit;

namespace DnsServerCore.Tests.Auth;

/// <summary>
/// What the web service does with the claims of an SSO sign-in its OIDC handler has validated: the
/// local user a first sign-in creates, and what later sign-ins update. No identity provider runs here.
/// The OIDC redirects and token validation before this step are in <see cref="OidcSignInTests"/>.
/// </summary>
public sealed class SsoSignInTests : IClassFixture<RunningWebService>
{
    private const string GroupMap = "dns-admins|DNS Administrators|dhcp-admins|DHCP Administrators";

    private readonly WebServiceHarness _web;

    public SsoSignInTests(RunningWebService running)
    {
        _web = running.Harness;
    }

    [Theory]
    [InlineData("groups")]
    [InlineData("roles")]
    [InlineData(ClaimTypes.Role)]
    public async Task FirstSignIn_InAMappedGroup_CreatesAnSsoUserInTheLocalGroup(string groupClaim)
    {
        await ConfigureAsync(allowSignup: true, onlyMappedUsers: true);
        string email = "mapped-" + groupClaim.Split('/').Last() + "@example.test";

        SsoOutcome outcome = await _web.FinishSsoLoginAsync(
            new Claim("sub", "sub-mapped-" + groupClaim),
            new Claim("email", email),
            new Claim("preferred_username", "mapped"),
            new Claim("name", "Mapped User"),
            new Claim(groupClaim, "dns-admins"),
            new Claim(groupClaim, "not-mapped")
        );

        Assert.Null(outcome.Error);
        Assert.Equal("/", outcome.Location);
        Assert.NotNull(outcome.Token);

        ApiReply session = (await _web.CallAsync("/api/user/session/get", outcome.Token)).EnsureOk();
        Assert.Equal(email, session.Root.GetProperty("username").GetString());
        Assert.Equal("Mapped User", session.Root.GetProperty("displayName").GetString());
        Assert.Equal("RemoteSSO", session.Root.GetProperty("type").GetString());
        JsonElement permissions = session.Root.GetProperty("info").GetProperty("permissions");
        Assert.True(permissions.GetProperty("Settings").GetProperty("canView").GetBoolean());
        Assert.False(permissions.GetProperty("Administration").GetProperty("canView").GetBoolean());

        JsonElement user = (await _web.GetUserAsync(email)).EnsureOk().Response;
        Assert.Equal(["DNS Administrators"], Groups(user));
        Assert.True(user.GetProperty("remotelyManagedGroups").GetBoolean());
    }

    [Fact]
    public async Task FirstSignIn_WithSignupOff_CreatesNoUser()
    {
        await ConfigureAsync(allowSignup: false, onlyMappedUsers: true);

        SsoOutcome outcome = await _web.FinishSsoLoginAsync(
            new Claim("sub", "sub-signup-off"),
            new Claim("email", "signup-off@example.test"),
            new Claim("groups", "dns-admins")
        );

        Assert.Equal(
            "SSO authentication succeeded but new user sign up is disabled. Please contact your administrator.",
            outcome.Error
        );
        Assert.Null(outcome.Token);
        await AssertNoUserAsync("signup-off@example.test");
    }

    [Fact]
    public async Task FirstSignIn_OutsideMappedGroups_CreatesNoUser_WhenSignupIsForMappedUsersOnly()
    {
        await ConfigureAsync(allowSignup: true, onlyMappedUsers: true);

        SsoOutcome outcome = await _web.FinishSsoLoginAsync(
            new Claim("sub", "sub-unmapped"),
            new Claim("email", "unmapped@example.test"),
            new Claim("groups", "not-mapped")
        );

        Assert.StartsWith(
            "SSO authentication succeeded but new user sign up is restricted only to members of mapped groups.",
            outcome.Error
        );
        Assert.Null(outcome.Token);
        await AssertNoUserAsync("unmapped@example.test");
    }

    [Fact]
    public async Task FirstSignIn_WhenSignupIsOpen_CreatesAUserWithOnlyEveryonesPermissions()
    {
        await ConfigureAsync(allowSignup: true, onlyMappedUsers: false);

        SsoOutcome outcome = await _web.FinishSsoLoginAsync(
            new Claim("sub", "sub-open"),
            new Claim("email", "open@example.test")
        );

        Assert.Null(outcome.Error);
        JsonElement permissions = (await _web.CallAsync("/api/user/session/get", outcome.Token)).EnsureOk()
            .Root.GetProperty("info").GetProperty("permissions");
        Assert.True(permissions.GetProperty("Zones").GetProperty("canView").GetBoolean());
        Assert.False(permissions.GetProperty("Settings").GetProperty("canView").GetBoolean());
        Assert.Empty(Groups((await _web.GetUserAsync("open@example.test")).EnsureOk().Response));
    }

    [Fact]
    public async Task FirstSignIn_WithAnEmailThatIsNoUsername_UsesThePreferredUsername()
    {
        await ConfigureAsync(allowSignup: true, onlyMappedUsers: false);

        SsoOutcome outcome = await _web.FinishSsoLoginAsync(
            new Claim("sub", "sub-plus"),
            new Claim("email", "plus+tag@example.test"),
            new Claim("preferred_username", "Plus-User")
        );

        Assert.Null(outcome.Error);
        ApiReply session = (await _web.CallAsync("/api/user/session/get", outcome.Token)).EnsureOk();
        Assert.Equal("plus-user", session.Root.GetProperty("username").GetString());
    }

    [Fact]
    public async Task FirstSignIn_WhoseNamesAreTaken_CreatesNoUser()
    {
        await ConfigureAsync(allowSignup: true, onlyMappedUsers: false);
        await _web.CreateUserAsync("taken@example.test");
        await _web.CreateUserAsync("taken");

        SsoOutcome outcome = await _web.FinishSsoLoginAsync(
            new Claim("sub", "sub-taken"),
            new Claim("email", "taken@example.test"),
            new Claim("preferred_username", "taken")
        );

        Assert.StartsWith(
            "SSO authentication succeeded but new user sign up failed due to unavailable username.",
            outcome.Error
        );
        JsonElement user = (await _web.GetUserAsync("taken@example.test")).EnsureOk().Response;
        Assert.Equal("Local", user.GetProperty("type").GetString());
    }

    [Fact]
    public async Task SignIn_WithoutASubject_IsRefused()
    {
        await ConfigureAsync(allowSignup: true, onlyMappedUsers: false);

        SsoOutcome outcome = await _web.FinishSsoLoginAsync(new Claim("email", "no-subject@example.test"));

        Assert.Equal(
            "SSO provider did not return name identifier information. Please contact your administrator.",
            outcome.Error
        );
        await AssertNoUserAsync("no-subject@example.test");
    }

    [Fact]
    public async Task NextSignIn_UpdatesUsernameDisplayNameAndGroups()
    {
        await ConfigureAsync(allowSignup: true, onlyMappedUsers: true);
        SsoOutcome first = await _web.FinishSsoLoginAsync(
            new Claim("sub", "sub-returning"),
            new Claim("email", "before@example.test"),
            new Claim("name", "Before"),
            new Claim("groups", "dns-admins")
        );
        Assert.Null(first.Error);

        SsoOutcome outcome = await _web.FinishSsoLoginAsync(
            new Claim("sub", "sub-returning"),
            new Claim("email", "after@example.test"),
            new Claim("name", "After"),
            new Claim("groups", "dhcp-admins")
        );

        Assert.Null(outcome.Error);
        await AssertNoUserAsync("before@example.test");
        JsonElement user = (await _web.GetUserAsync("after@example.test")).EnsureOk().Response;
        Assert.Equal("After", user.GetProperty("displayName").GetString());
        Assert.Equal(["DHCP Administrators"], Groups(user));
    }

    /// <summary>
    /// When signup is for mapped users only, a returning user in no mapped group is refused as a new one is,
    /// rather than signed in with only the Everyone group. Their groups stay as the last sign-in left them.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task NextSignIn_OutsideMappedGroups_IsRefused_WhenSignupIsForMappedUsersOnly(bool allowSignup)
    {
        await ConfigureAsync(allowSignup: true, onlyMappedUsers: true);
        string email = "lost-group-" + allowSignup.ToString().ToLowerInvariant() + "@example.test";
        Claim subject = new("sub", "sub-" + email);
        await _web.FinishSsoLoginAsync(subject, new Claim("email", email), new Claim("groups", "dns-admins"));
        await ConfigureAsync(allowSignup, onlyMappedUsers: true);

        SsoOutcome unmapped = await _web.FinishSsoLoginAsync(
            subject,
            new Claim("email", email),
            new Claim("groups", "not-mapped")
        );
        SsoOutcome noGroups = await _web.FinishSsoLoginAsync(subject, new Claim("email", email));
        SsoOutcome[] outcomes = [unmapped, noGroups];

        foreach (SsoOutcome outcome in outcomes)
        {
            Assert.Equal(
                "SSO authentication succeeded but sign in is restricted only to members of mapped groups. "
                + "Please contact your administrator.",
                outcome.Error
            );
            Assert.Null(outcome.Token);
        }

        Assert.Equal(["DNS Administrators"], Groups((await _web.GetUserAsync(email)).EnsureOk().Response));
    }

    [Fact]
    public async Task NextSignIn_OutsideMappedGroups_SignsInWithEveryone_WhenSignupIsOpenToAll()
    {
        await ConfigureAsync(allowSignup: true, onlyMappedUsers: true);
        await _web.FinishSsoLoginAsync(
            new Claim("sub", "sub-open-lost-group"),
            new Claim("email", "open-lost-group@example.test"),
            new Claim("groups", "dns-admins")
        );
        await ConfigureAsync(allowSignup: true, onlyMappedUsers: false);

        SsoOutcome outcome = await _web.FinishSsoLoginAsync(
            new Claim("sub", "sub-open-lost-group"),
            new Claim("email", "open-lost-group@example.test"),
            new Claim("groups", "not-mapped")
        );

        Assert.Null(outcome.Error);
        Assert.NotNull(outcome.Token);
        Assert.Empty(Groups((await _web.GetUserAsync("open-lost-group@example.test")).EnsureOk().Response));
    }

    [Fact]
    public async Task DisabledSsoUser_IsRefused()
    {
        await ConfigureAsync(allowSignup: true, onlyMappedUsers: false);
        await _web.FinishSsoLoginAsync(
            new Claim("sub", "sub-disabled"),
            new Claim("email", "sso-disabled@example.test")
        );
        (await _web.SetUserAsync("sso-disabled@example.test", ("disabled", "true"))).EnsureOk();

        SsoOutcome outcome = await _web.FinishSsoLoginAsync(
            new Claim("sub", "sub-disabled"),
            new Claim("email", "sso-disabled@example.test")
        );

        Assert.Equal("User account is disabled. Please contact your administrator.", outcome.Error);
        Assert.Null(outcome.Token);
    }

    [Fact]
    public async Task SsoUser_CannotSignInWithAPassword()
    {
        await ConfigureAsync(allowSignup: true, onlyMappedUsers: false);
        await _web.FinishSsoLoginAsync(
            new Claim("sub", "sub-password"),
            new Claim("email", "sso-password@example.test")
        );

        ApiReply login = await _web.LoginAsync(
            "sso-password@example.test",
            "any-password",
            client: IPAddress.Parse("203.0.113.1")
        );

        login.AssertError("Invalid username or password for user: sso-password@example.test");
    }

    private async Task ConfigureAsync(bool allowSignup, bool onlyMappedUsers)
    {
        (await _web.CallAsync(
            "/api/admin/sso/set",
            await _web.AdminTokenAsync(),
            ("ssoAllowSignup", allowSignup ? "true" : "false"),
            ("ssoAllowSignupOnlyForMappedUsers", onlyMappedUsers ? "true" : "false"),
            ("ssoGroupMap", GroupMap)
        )).EnsureOk();
    }

    private async Task AssertNoUserAsync(string username) =>
        (await _web.GetUserAsync(username)).AssertError("No such user exists: " + username);

    private static string[] Groups(JsonElement user) =>
        [.. user.GetProperty("memberOfGroups").EnumerateArray().Select(static group => group.GetString() ?? "")];
}
