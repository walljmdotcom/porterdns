using System.Linq;
using System.Net;
using System.Net.Http;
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
    private static readonly (string KeycloakGroup, string Group)[] GroupMap =
        [("dns-admins", "DNS Administrators"), ("dhcp-admins", "DHCP Administrators")];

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
        Configure(allowSignup: true, onlyMappedUsers: true);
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
        Assert.Equal("/console/", outcome.Location);
        Assert.NotNull(outcome.Token);

        JsonElement me = await MeAsync(outcome.Token);
        Assert.Equal(email, me.GetProperty("username").GetString());
        Assert.Equal("Mapped User", me.GetProperty("displayName").GetString());
        Assert.Equal("keycloak", me.GetProperty("type").GetString());
        JsonElement permissions = me.GetProperty("permissions");
        Assert.True(permissions.GetProperty("settings").GetProperty("view").GetBoolean());
        Assert.False(permissions.GetProperty("administration").GetProperty("view").GetBoolean());

        Assert.Equal(["DNS Administrators", "Everyone"], Groups(await UserAsync(email)));
    }

    [Fact]
    public async Task FirstSignIn_WithSignupOff_CreatesNoUser()
    {
        Configure(allowSignup: false, onlyMappedUsers: true);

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
        Configure(allowSignup: true, onlyMappedUsers: true);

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
        Configure(allowSignup: true, onlyMappedUsers: false);

        SsoOutcome outcome = await _web.FinishSsoLoginAsync(
            new Claim("sub", "sub-open"),
            new Claim("email", "open@example.test")
        );

        Assert.Null(outcome.Error);
        JsonElement permissions = (await MeAsync(outcome.Token)).GetProperty("permissions");
        Assert.True(permissions.GetProperty("zones").GetProperty("view").GetBoolean());
        Assert.False(permissions.GetProperty("settings").GetProperty("view").GetBoolean());
        Assert.Equal(["Everyone"], Groups(await UserAsync("open@example.test")));
    }

    [Fact]
    public async Task FirstSignIn_WithAnEmailThatIsNoUsername_UsesThePreferredUsername()
    {
        Configure(allowSignup: true, onlyMappedUsers: false);

        SsoOutcome outcome = await _web.FinishSsoLoginAsync(
            new Claim("sub", "sub-plus"),
            new Claim("email", "plus+tag@example.test"),
            new Claim("preferred_username", "Plus-User")
        );

        Assert.Null(outcome.Error);
        Assert.Equal("plus-user", (await MeAsync(outcome.Token)).GetProperty("username").GetString());
    }

    [Fact]
    public async Task FirstSignIn_WhoseNamesAreTaken_CreatesNoUser()
    {
        Configure(allowSignup: true, onlyMappedUsers: false);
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
        Assert.Equal("local", (await UserAsync("taken@example.test")).GetProperty("type").GetString());
    }

    [Fact]
    public async Task SignIn_WithoutASubject_IsRefused()
    {
        Configure(allowSignup: true, onlyMappedUsers: false);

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
        Configure(allowSignup: true, onlyMappedUsers: true);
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
        JsonElement user = await UserAsync("after@example.test");
        Assert.Equal("After", user.GetProperty("displayName").GetString());
        Assert.Equal(["DHCP Administrators", "Everyone"], Groups(user));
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
        Configure(allowSignup: true, onlyMappedUsers: true);
        string email = "lost-group-" + allowSignup.ToString().ToLowerInvariant() + "@example.test";
        Claim subject = new("sub", "sub-" + email);
        await _web.FinishSsoLoginAsync(subject, new Claim("email", email), new Claim("groups", "dns-admins"));
        Configure(allowSignup, onlyMappedUsers: true);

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

        Assert.Equal(["DNS Administrators", "Everyone"], Groups(await UserAsync(email)));
    }

    [Fact]
    public async Task NextSignIn_OutsideMappedGroups_SignsInWithEveryone_WhenSignupIsOpenToAll()
    {
        Configure(allowSignup: true, onlyMappedUsers: true);
        await _web.FinishSsoLoginAsync(
            new Claim("sub", "sub-open-lost-group"),
            new Claim("email", "open-lost-group@example.test"),
            new Claim("groups", "dns-admins")
        );
        Configure(allowSignup: true, onlyMappedUsers: false);

        SsoOutcome outcome = await _web.FinishSsoLoginAsync(
            new Claim("sub", "sub-open-lost-group"),
            new Claim("email", "open-lost-group@example.test"),
            new Claim("groups", "not-mapped")
        );

        Assert.Null(outcome.Error);
        Assert.NotNull(outcome.Token);
        Assert.Equal(["Everyone"], Groups(await UserAsync("open-lost-group@example.test")));
    }

    [Fact]
    public async Task DisabledSsoUser_IsRefused()
    {
        Configure(allowSignup: true, onlyMappedUsers: false);
        await _web.FinishSsoLoginAsync(
            new Claim("sub", "sub-disabled"),
            new Claim("email", "sso-disabled@example.test")
        );
        (await _web.PatchUserAsync("sso-disabled@example.test", new { disabled = true })).Expect(HttpStatusCode.OK);

        SsoOutcome outcome = await _web.FinishSsoLoginAsync(
            new Claim("sub", "sub-disabled"),
            new Claim("email", "sso-disabled@example.test")
        );

        Assert.Equal("User account is disabled. Please contact your administrator.", outcome.Error);
        Assert.Null(outcome.Token);
    }

    private void Configure(bool allowSignup, bool onlyMappedUsers) =>
        _web.ConfigureSso(allowSignup, onlyMappedUsers, GroupMap);

    private async Task<JsonElement> MeAsync(string? session) =>
        (await _web.V1Async(HttpMethod.Get, "me", session: session)).Expect(HttpStatusCode.OK).Json;

    private async Task<V1Reply> GetUserAsync(string username) =>
        await _web.V1Async(HttpMethod.Get, "users/" + username, session: await _web.AdminSessionAsync());

    private async Task<JsonElement> UserAsync(string username) =>
        (await GetUserAsync(username)).Expect(HttpStatusCode.OK).Json;

    private async Task AssertNoUserAsync(string username) =>
        (await GetUserAsync(username)).Expect(HttpStatusCode.NotFound, "not-found");

    private static string[] Groups(JsonElement user) =>
        [.. user.GetProperty("groups").EnumerateArray().Select(static group => group.GetString() ?? "")];
}
