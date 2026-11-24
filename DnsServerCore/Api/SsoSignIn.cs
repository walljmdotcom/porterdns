#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Security.Claims;
using System.Threading.Tasks;
using DnsServerCore.Auth;
using Microsoft.AspNetCore.Http;

namespace DnsServerCore.Api;

/// <summary>
/// Finishes a Keycloak sign-in once the OIDC handler has the user's claims: finds the local user for the identity,
/// or makes one when sign-up is allowed, brings the user's name and groups in line with what Keycloak says, starts
/// a console session, and sends the browser back to the page it came from. A sign-in that is refused goes back to
/// the sign-in page with the reason.
/// </summary>
internal sealed class SsoSignIn
{
    private const string ContactAdmin = " Please contact your administrator.";

    private readonly AuthManager _auth;
    private readonly LogManager _log;
    private readonly Func<HttpContext, IPEndPoint> _clientOf;

    public SsoSignIn(AuthManager auth, LogManager log, Func<HttpContext, IPEndPoint> clientOf)
    {
        _auth = auth;
        _log = log;
        _clientOf = clientOf;
    }

    /// <param name="returnPath">The console path to go back to; the console's first page when null.</param>
    public async Task FinishAsync(HttpContext context, ClaimsPrincipal principal, string? returnPath)
    {
        try
        {
            await FinishCoreAsync(context, principal, returnPath);
        }
        catch (Exception ex)
        {
            _log.Write(ex);
            Refuse(context, "An error occurred while logging in with SSO user.");
        }
    }

    private async Task FinishCoreAsync(HttpContext context, ClaimsPrincipal principal, string? returnPath)
    {
        IPEndPoint client = _clientOf(context);

        string? identifier = principal.FindFirst("sub")?.Value
            ?? principal.FindFirst(ClaimTypes.NameIdentifier)?.Value
            ?? principal.FindFirst("http://schemas.microsoft.com/identity/claims/objectidentifier")?.Value;

        if (string.IsNullOrEmpty(identifier))
        {
            string claims = string.Join(", ", principal.Claims.Select(static c => c.Type).Distinct().Order());
            _log.Write(client, "SSO provider did not return name identifier (received claims: " + claims + ").");
            Refuse(context, "SSO provider did not return name identifier information.");
            return;
        }

        string? email = principal.FindFirst("email")?.Value ?? principal.FindFirst(ClaimTypes.Email)?.Value;
        string? username = principal.FindFirst("preferred_username")?.Value
            ?? principal.FindFirst("upn")?.Value
            ?? principal.FindFirst(ClaimTypes.Upn)?.Value
            ?? principal.FindFirst("nickname")?.Value;
        string? displayName = principal.FindFirst("name")?.Value
            ?? principal.FindFirst(ClaimTypes.Name)?.Value
            ?? principal.FindFirst(ClaimTypes.GivenName)?.Value;

        List<string> remoteGroups =
        [
            .. principal.Claims
                .Where(static claim => claim.Type is "groups" or "roles" or ClaimTypes.Role)
                .Select(static claim => claim.Value),
        ];

        string claimed = Describe(displayName, username, email);
        string who = claimed.Length == 0 ? "." : " (" + claimed + ").";

        User? user = _auth.GetSsoUser(identifier);
        if (user is null)
        {
            if (!_auth.SsoAllowSignup)
            {
                _log.Write(client, "SSO authentication succeeded but new user sign up is disabled" + who);
                Refuse(context, "SSO authentication succeeded but new user sign up is disabled.");
                return;
            }

            if (_auth.SsoAllowSignupOnlyForMappedUsers && !IsInMappedGroup(remoteGroups))
            {
                const string restricted =
                    "SSO authentication succeeded but new user sign up is restricted only to members of mapped groups";
                _log.Write(client, restricted + who);
                Refuse(context, restricted + ".");
                return;
            }

            if (FreeUsername(email, username) is not string localUsername)
            {
                const string taken =
                    "SSO authentication succeeded but new user sign up failed due to unavailable username";
                _log.Write(client, taken + who);
                Refuse(context, taken + ".");
                return;
            }

            user = _auth.CreateSsoUser(displayName, localUsername, identifier);
            _log.Write(
                client,
                "SSO user account was created successfully with username: " + user.Username
                + (claimed.Length == 0 ? "" : " (" + claimed + ").")
            );
        }
        else
        {
            if (user.Disabled)
            {
                _log.Write(client, "[" + user.Username + "] SSO user failed to log in due to disabled local account.");
                Refuse(context, "User account is disabled.");
                return;
            }

            // A returning user who left every mapped group is refused like a new one, not kept with only Everyone.
            if (_auth.SsoAllowSignupOnlyForMappedUsers && !IsInMappedGroup(remoteGroups))
            {
                _log.Write(
                    client,
                    "[" + user.Username + "] SSO user failed to log in since sign in is restricted only to members of "
                    + "mapped groups."
                );
                Refuse(
                    context,
                    "SSO authentication succeeded but sign in is restricted only to members of mapped groups."
                );
                return;
            }

            // The local username follows the email or username Keycloak has now, when that name is free.
            bool sameName = user.Username.Equals(email, StringComparison.OrdinalIgnoreCase)
                || user.Username.Equals(username, StringComparison.OrdinalIgnoreCase);
            if (!sameName && (FreeUsername(email, username) is string newUsername))
            {
                string before = user.Username;
                _auth.ChangeUsername(user, newUsername);
                _log.Write(client, $"SSO user account's username was changed from '{before}' to '{user.Username}'.");
            }

            if (!string.Equals(user.DisplayName, displayName, StringComparison.Ordinal))
                user.DisplayName = displayName;
        }

        SyncGroups(user, remoteGroups);

        ConsoleSessions.Start(context, _auth, user, ConsoleSignInMethod.Keycloak, client.Address);
        _log.Write(client, "[" + user.Username + "] SSO user signed in to the console.");
        await _auth.SaveAsync();

        context.Response.Redirect(returnPath ?? ConsoleSso.ConsoleRoot);
    }

    /// <summary>
    /// Puts the user in the local groups Keycloak's groups map to, and in Everyone, and out of every other group.
    /// With no map set, the user's groups are left as they are.
    /// </summary>
    private void SyncGroups(User user, List<string> remoteGroups)
    {
        IReadOnlyDictionary<string, string>? map = _auth.SsoGroupMap;
        if (map is null)
            return;

        Dictionary<string, Group> groups = new(4);
        foreach (string remoteGroup in remoteGroups)
        {
            if (map.TryGetValue(remoteGroup, out string? localGroup) && (_auth.GetGroup(localGroup) is Group group))
                groups.TryAdd(group.Name.ToLowerInvariant(), group);
        }

        if (_auth.GetGroup(Group.EVERYONE) is Group everyone)
            groups[everyone.Name.ToLowerInvariant()] = everyone;

        user.SyncGroups(groups);
    }

    private bool IsInMappedGroup(List<string> remoteGroups)
    {
        IReadOnlyDictionary<string, string>? map = _auth.SsoGroupMap;
        if (map is null)
            return false;

        foreach (string remoteGroup in remoteGroups)
        {
            if (map.TryGetValue(remoteGroup, out string? localGroup) && (_auth.GetGroup(localGroup) is not null))
                return true;
        }

        return false;
    }

    /// <summary>The email, or failing that the username, when it is a valid local username nobody has.</summary>
    private string? FreeUsername(string? email, string? username)
    {
        if ((email is not null) && User.IsUsernameValid(email) && (_auth.GetUser(email) is null))
            return email;

        if ((username is not null) && User.IsUsernameValid(username) && (_auth.GetUser(username) is null))
            return username;

        return null;
    }

    private static string Describe(string? displayName, string? username, string? email)
    {
        string text = "";
        if (displayName is not null)
            text = "claimDisplayName: " + displayName + "; ";

        if (username is not null)
            text += "claimUsername: " + username + "; ";

        if (email is not null)
            text += "claimEmail: " + email + "; ";

        return text.TrimEnd();
    }

    private static void Refuse(HttpContext context, string reason) =>
        context.Response.Redirect(ConsoleSso.ErrorLocation(reason + ContactAdmin));
}
