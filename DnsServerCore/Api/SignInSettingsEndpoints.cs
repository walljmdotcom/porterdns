#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DnsServerCore.Auth;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace DnsServerCore.Api;

internal sealed record GroupMapEntry(string KeycloakGroup, string Group);

internal sealed record OidcSettingsResponse(
    bool Enabled,
    string? Authority,
    string? ClientId,
    bool ClientSecretSet,
    IReadOnlyList<string> Scopes,
    string? MetadataAddress,
    bool AllowSignUp,
    bool SignUpOnlyMappedGroups,
    IReadOnlyList<GroupMapEntry> GroupMap
);

internal sealed record SignInSettingsResponse(OidcSettingsResponse Oidc, int IdleTimeoutSeconds);

internal sealed record GroupMapEntryRequest(string? KeycloakGroup, string? Group);

/// <param name="ClientSecret">Absent or null keeps the stored secret; an empty string clears it.</param>
internal sealed record OidcSettingsRequest(
    bool? Enabled,
    string? Authority,
    string? ClientId,
    string? ClientSecret,
    IReadOnlyList<string>? Scopes,
    string? MetadataAddress,
    bool? AllowSignUp,
    bool? SignUpOnlyMappedGroups,
    IReadOnlyList<GroupMapEntryRequest>? GroupMap
);

internal sealed record SignInSettingsRequest(OidcSettingsRequest? Oidc, int? IdleTimeoutSeconds);

/// <summary>
/// The sign-in settings at /api/v1/settings/sign-in: single sign-on through Keycloak, the group map that sets a
/// Keycloak user's groups at each sign-in, and the console's idle timeout. Reading needs administration: view;
/// changing needs administration: delete and a console session.
/// </summary>
internal sealed class SignInSettingsEndpoints
{
    private const int MaxLength = 255;

    private readonly IApiHost _host;

    private SignInSettingsEndpoints(IApiHost host)
    {
        _host = host;
    }

    public static void Map(RouteGroupBuilder api, IApiHost host)
    {
        SignInSettingsEndpoints endpoints = new(host);
        RouteGroupBuilder signIn = api.MapGroup("/settings/sign-in").RequireSection(PermissionSection.Administration);

        signIn.MapGet("", endpoints.Get);
        signIn.MapPut("", endpoints.ReplaceAsync)
            .RequirePermission(PermissionSection.Administration, PermissionFlag.Delete)
            .RequireConsoleSession();
    }

    private IResult Get() => ApiJson.Ok(Describe(_host.AuthManager));

    /// <summary>
    /// Replaces the sign-in settings. A change to how the server reaches Keycloak restarts the web service after
    /// this response, unless single sign-on stays off.
    /// </summary>
    private async Task<IResult> ReplaceAsync(HttpContext context, CancellationToken cancellationToken)
    {
        UserSession caller = ApiCaller.Require(context);
        SignInSettingsRequest body = await ApiJson.ReadBodyAsync<SignInSettingsRequest>(
            context.Request,
            cancellationToken
        );
        AuthManager authManager = _host.AuthManager;
        Dictionary<string, string[]> errors = new(StringComparer.Ordinal);

        if (body.IdleTimeoutSeconds is not int idleTimeoutSeconds)
        {
            errors["idleTimeoutSeconds"] = ["Enter the idle timeout."];
            idleTimeoutSeconds = 0;
        }
        else if (idleTimeoutSeconds is < AuthManager.MinIdleTimeoutSeconds or > AuthManager.MaxIdleTimeoutSeconds)
        {
            errors["idleTimeoutSeconds"] = ["Must be from 60 seconds to 7 days."];
        }

        if (body.Oidc is not OidcSettingsRequest oidc)
            return ApiProblem.ValidationFailed(new Dictionary<string, string[]>(errors) { ["oidc"] = ["Required."] });

        Uri? authority = ReadAddress(oidc.Authority, "oidc.authority", errors);
        Uri? metadataAddress = ReadAddress(oidc.MetadataAddress, "oidc.metadataAddress", errors);
        CheckLength(oidc.ClientId, "oidc.clientId", errors);
        CheckLength(oidc.ClientSecret, "oidc.clientSecret", errors);

        Require(oidc.Enabled, "oidc.enabled", errors);
        Require(oidc.AllowSignUp, "oidc.allowSignUp", errors);
        Require(oidc.SignUpOnlyMappedGroups, "oidc.signUpOnlyMappedGroups", errors);

        HashSet<string> scopes = new(StringComparer.Ordinal);
        if (oidc.Scopes is null)
            errors["oidc.scopes"] = ["Required."];
        else if ((oidc.Scopes.Count > MaxLength)
            || oidc.Scopes.Any(static scope => scope is not { Length: > 0 and <= MaxLength }))
        {
            errors["oidc.scopes"] = ["List up to 255 scopes of 1 to 255 characters."];
        }
        else
            scopes.UnionWith(oidc.Scopes);

        Dictionary<string, string> groupMap = new(StringComparer.Ordinal);
        if (oidc.GroupMap is null)
        {
            errors["oidc.groupMap"] = ["Required."];
        }
        else
        {
            List<string> problems = [];

            foreach (GroupMapEntryRequest? entry in oidc.GroupMap)
            {
                if ((entry?.KeycloakGroup is not string keycloakGroup) || (keycloakGroup.Length is 0 or > MaxLength))
                {
                    problems.Add("Each entry needs a Keycloak group of 1 to 255 characters.");
                    continue;
                }

                if ((entry?.Group is not string group) || (group.Length is 0 or > MaxLength)
                    || (authManager.GetGroup(group) is not Group localGroup))
                {
                    problems.Add("No local group is named '" + entry?.Group + "'.");
                    continue;
                }

                if (!groupMap.TryAdd(keycloakGroup, localGroup.Name))
                    problems.Add("'" + keycloakGroup + "' is mapped twice.");
            }

            if (groupMap.Count > MaxLength)
                problems.Add("Map at most 255 groups.");

            if (problems.Count > 0)
                errors["oidc.groupMap"] = [.. problems];
        }

        if ((errors.Count > 0) || (oidc.Enabled is not bool enabled) || (oidc.AllowSignUp is not bool allowSignUp)
            || (oidc.SignUpOnlyMappedGroups is not bool signUpOnlyMappedGroups))
        {
            return ApiProblem.ValidationFailed(errors);
        }

        bool wasEnabled = authManager.SsoEnabled;
        string? clientId = string.IsNullOrEmpty(oidc.ClientId) ? null : oidc.ClientId;
        string? clientSecret = oidc.ClientSecret is null
            ? authManager.SsoClientSecret
            : oidc.ClientSecret.Length == 0 ? null : oidc.ClientSecret;

        bool reachChanged = (enabled != wasEnabled) || (authority != authManager.SsoAuthority)
            || (clientId != authManager.SsoClientId) || (clientSecret != authManager.SsoClientSecret)
            || (metadataAddress != authManager.SsoMetadataAddress);

        authManager.SsoEnabled = enabled;
        authManager.SsoAuthority = authority;
        authManager.SsoClientId = clientId;
        authManager.SsoClientSecret = clientSecret;
        authManager.SsoMetadataAddress = metadataAddress;

        IReadOnlySet<string> previousScopes = authManager.SsoScopes;
        authManager.SsoScopes = scopes;
        reachChanged |= !previousScopes.SetEquals(authManager.SsoScopes);

        authManager.SsoAllowSignup = allowSignUp;
        authManager.SsoAllowSignupOnlyForMappedUsers = signUpOnlyMappedGroups;
        authManager.SsoGroupMap = groupMap;
        authManager.IdleTimeoutSeconds = idleTimeoutSeconds;

        await authManager.SaveAsync();
        _host.Log.Write(
            _host.GetClientEndPoint(context),
            "[" + caller.User.Username + "] Sign-in settings were updated."
        );

        if (reachChanged && (wasEnabled || enabled))
            _host.RestartWebService();

        return ApiJson.Ok(Describe(authManager));
    }

    private static SignInSettingsResponse Describe(AuthManager authManager)
    {
        List<string> scopes = [.. authManager.SsoScopes];
        scopes.Sort(StringComparer.Ordinal);

        List<GroupMapEntry> groupMap = [.. (authManager.SsoGroupMap ?? new Dictionary<string, string>())
            .OrderBy(static entry => entry.Key, StringComparer.Ordinal)
            .Select(static entry => new GroupMapEntry(entry.Key, entry.Value))];

        return new SignInSettingsResponse(
            new OidcSettingsResponse(
                authManager.SsoEnabled,
                authManager.SsoAuthority?.OriginalString,
                authManager.SsoClientId,
                !string.IsNullOrEmpty(authManager.SsoClientSecret),
                scopes,
                authManager.SsoMetadataAddress?.OriginalString,
                authManager.SsoAllowSignup,
                authManager.SsoAllowSignupOnlyForMappedUsers,
                groupMap
            ),
            authManager.IdleTimeoutSeconds
        );
    }

    /// <summary>An absolute http or https URL of at most 255 characters, or null.</summary>
    private static Uri? ReadAddress(string? value, string field, Dictionary<string, string[]> errors)
    {
        if (string.IsNullOrEmpty(value))
            return null;

        if ((value.Length <= MaxLength) && Uri.TryCreate(value, UriKind.Absolute, out Uri? address)
            && (address.Scheme == Uri.UriSchemeHttp || address.Scheme == Uri.UriSchemeHttps))
        {
            return address;
        }

        errors[field] = ["Enter an http or https address of at most 255 characters."];
        return null;
    }

    private static void CheckLength(string? value, string field, Dictionary<string, string[]> errors)
    {
        if ((value is not null) && (value.Length > MaxLength))
            errors[field] = ["Use at most 255 characters."];
    }

    private static void Require(bool? value, string field, Dictionary<string, string[]> errors)
    {
        if (value is null)
            errors[field] = ["Required."];
    }
}
