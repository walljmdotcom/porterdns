#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using DnsServerCore.Auth;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace DnsServerCore.Api;

internal sealed record CreateTokenRequest(
    string? Name,
    IReadOnlyDictionary<string, SectionFlags>? Permissions,
    DateTime? ExpiresAt
);

internal sealed record TokenResponse(
    string Id,
    string Name,
    string CreatedBy,
    IReadOnlyDictionary<string, SectionFlags> Permissions,
    DateTime CreatedAt,
    DateTime? ExpiresAt,
    DateTime? LastUsedAt,
    string? LastUsedFrom
);

/// <param name="Token">The secret, shown only in this response.</param>
internal sealed record CreatedTokenResponse(
    string Id,
    string Name,
    string CreatedBy,
    IReadOnlyDictionary<string, SectionFlags> Permissions,
    DateTime CreatedAt,
    DateTime? ExpiresAt,
    DateTime? LastUsedAt,
    string? LastUsedFrom,
    string Token
);

/// <summary>
/// API tokens under /api/v1/tokens. Each needs only a caller for their own tokens; everyone's take administration:
/// view to list, administration: modify to edit, and administration: delete to revoke.
/// </summary>
internal sealed class TokenEndpoints
{
    private readonly IApiHost _host;

    private TokenEndpoints(IApiHost host)
    {
        _host = host;
    }

    public static void Map(RouteGroupBuilder api, IApiHost host)
    {
        TokenEndpoints endpoints = new(host);
        RouteGroupBuilder tokens = api.MapGroup("/tokens").AllowAnySignedInCaller();

        tokens.MapGet("", endpoints.List);
        tokens.MapPost("", endpoints.CreateAsync).RequireWebSession();
        tokens.MapPatch("/{id}", endpoints.UpdateAsync).RequireWebSession();
        tokens.MapDelete("/{id}", endpoints.RevokeAsync);
    }

    /// <summary>The caller's own tokens, or everyone's when the caller holds administration: view.</summary>
    private IResult List(HttpContext context)
    {
        UserSession caller = ApiCaller.Require(context);
        AuthManager authManager = _host.AuthManager;
        bool everyone = authManager.IsPermitted(PermissionSection.Administration, caller, PermissionFlag.View);

        List<TokenResponse> items = [.. ScopedTokens(authManager)
            .Where(token => everyone || caller.User.Equals(token.User))
            .OrderByDescending(static token => token.CreatedAt)
            .Select(Describe)];

        return ApiJson.Ok(new ItemsResponse<TokenResponse>(items));
    }

    /// <summary>
    /// Makes a token with its own permission set, which can't hold a flag the caller lacks. The secret is in this
    /// response only; the server keeps its hash.
    /// </summary>
    private async Task<IResult> CreateAsync(HttpContext context, CancellationToken cancellationToken)
    {
        UserSession caller = ApiCaller.Require(context);
        User maker = caller.User;
        CreateTokenRequest body = await ApiJson.ReadBodyAsync<CreateTokenRequest>(context.Request, cancellationToken);
        AuthManager authManager = _host.AuthManager;

        Dictionary<string, string[]> errors = new(StringComparer.Ordinal);
        string? name = CheckName(body.Name, errors);
        CheckExpiry(body.ExpiresAt, errors);

        Dictionary<PermissionSection, PermissionFlag> permissions = [];

        if (body.Permissions is null)
        {
            errors["permissions"] = ["Choose the token's permissions."];
        }
        else
        {
            foreach (KeyValuePair<string, SectionFlags> entry in body.Permissions)
            {
                string field = "permissions." + entry.Key;

                if (!ApiSections.TryParse(entry.Key, out PermissionSection section))
                {
                    errors[field] = ["Not a section."];
                    continue;
                }

                PermissionFlag wanted = ApiSections.ToFlags(entry.Value);
                PermissionFlag lacking = wanted & ~authManager.FlagsOf(section, maker);

                if (lacking != PermissionFlag.None)
                {
                    errors[field] = [LackingMessage(lacking)];
                    continue;
                }

                if (wanted != PermissionFlag.None)
                    permissions[section] = wanted;
            }
        }

        if ((name is null) || (errors.Count > 0))
            return ApiProblem.ValidationFailed(errors);

        (string secret, string key) = ApiTokens.Generate();
        UserSession token = authManager.CreateScopedToken(key, name, maker, permissions, body.ExpiresAt);
        await authManager.SaveAsync();

        IPEndPoint client = _host.GetClientEndPoint(context);
        _host.Log.Write(client, "[" + maker.Username + "] API token [" + name + "] was created.");

        TokenResponse record = Describe(token);
        return ApiJson.Created(
            new CreatedTokenResponse(
                record.Id,
                record.Name,
                record.CreatedBy,
                record.Permissions,
                record.CreatedAt,
                record.ExpiresAt,
                record.LastUsedAt,
                record.LastUsedFrom,
                secret
            )
        );
    }

    /// <summary>
    /// Applies a merge patch to a token's name, permissions, and expiry, checking every field before any is applied.
    /// The secret doesn't change. The token's next request holds the new set.
    /// </summary>
    private async Task<IResult> UpdateAsync(HttpContext context, string id, CancellationToken cancellationToken)
    {
        UserSession caller = ApiCaller.Require(context);
        User editor = caller.User;
        AuthManager authManager = _host.AuthManager;
        bool everyone = authManager.IsPermitted(PermissionSection.Administration, caller, PermissionFlag.Modify);

        if ((FindToken(authManager, caller, id, everyone) is not UserSession token)
            || (token.Terms is not TokenTerms current))
        {
            return ApiProblem.NotFound();
        }

        MergePatch patch = await ApiJson.ReadMergePatchAsync(context.Request, cancellationToken);
        Dictionary<string, string[]> errors = patch.Errors;

        string name = current.Name;
        if (patch.TryGetString("name", false, out string? requestedName))
            name = CheckName(requestedName, errors) ?? name;

        DateTime? expiresAt = current.ExpiresAt;
        if (patch.TryGetTimestamp("expiresAt", true, out DateTime? requestedExpiry))
        {
            CheckExpiry(requestedExpiry, errors);
            expiresAt = requestedExpiry;
        }

        IReadOnlyDictionary<PermissionSection, PermissionFlag> permissions = current.Permissions;
        if (patch.TryGetObject("permissions", out JsonObject? changes))
            permissions = MergePermissions(current.Permissions, changes, authManager, editor, errors);

        if (errors.Count > 0)
            return ApiProblem.ValidationFailed(errors);

        List<string> changed = new(3);
        if (!string.Equals(name, current.Name, StringComparison.Ordinal))
            changed.Add("name");

        if (!SamePermissions(permissions, current.Permissions))
            changed.Add("permissions");

        if (expiresAt != current.ExpiresAt)
            changed.Add("expiry");

        if (changed.Count > 0)
        {
            authManager.EditScopedToken(token, editor, name, permissions, expiresAt);
            await authManager.SaveAsync();
            _host.Log.Write(
                _host.GetClientEndPoint(context),
                "[" + editor.Username + "] API token [" + current.Name + "] of " + token.User.Username
                + " was changed: " + string.Join(", ", changed) + "."
            );
        }

        return ApiJson.Ok(Describe(token));
    }

    /// <summary>Revokes a token. Takes effect on its next request.</summary>
    private async Task<IResult> RevokeAsync(HttpContext context, string id)
    {
        UserSession caller = ApiCaller.Require(context);
        AuthManager authManager = _host.AuthManager;
        bool everyone = authManager.IsPermitted(PermissionSection.Administration, caller, PermissionFlag.Delete);

        if (FindToken(authManager, caller, id, everyone) is not UserSession token)
            return ApiProblem.NotFound();

        authManager.DeleteSession(token.Token);
        await authManager.SaveAsync();
        _host.Log.Write(
            _host.GetClientEndPoint(context),
            "[" + caller.User.Username + "] API token [" + token.TokenName + "] of " + token.User.Username
            + " was revoked."
        );

        return TypedResults.NoContent();
    }

    private static IEnumerable<UserSession> ScopedTokens(AuthManager authManager) =>
        authManager.Sessions.Where(token =>
            (token.Type == UserSessionType.ScopedToken) && (token.User is not null)
            && !token.HasExpired(authManager.IdleTimeoutSeconds)
        );

    /// <summary>
    /// The live token with this ID: any, when <paramref name="everyone"/> is set, or else only one the caller made.
    /// </summary>
    private static UserSession? FindToken(AuthManager authManager, UserSession caller, string id, bool everyone) =>
        ScopedTokens(authManager).FirstOrDefault(token =>
            (everyone || caller.User.Equals(token.User))
            && string.Equals(ApiKeys.IdOf(token), id, StringComparison.Ordinal)
        );

    /// <summary>The trimmed name, or null with the error recorded under <c>name</c>.</summary>
    private static string? CheckName(string? name, Dictionary<string, string[]> errors)
    {
        string? trimmed = name?.Trim();

        if (string.IsNullOrEmpty(trimmed))
            errors["name"] = ["Enter a name."];
        else if (trimmed.Length > 255)
            errors["name"] = ["Use at most 255 characters."];
        else
            return trimmed;

        return null;
    }

    private static void CheckExpiry(DateTime? expiresAt, Dictionary<string, string[]> errors)
    {
        if ((expiresAt is DateTime expiry) && (expiry <= DateTime.UtcNow))
            errors["expiresAt"] = ["Must be in the future."];
    }

    /// <summary>
    /// Applies a merge patch to a token's set. A section left out keeps its flags and a null one loses them all;
    /// within a section, a flag left out keeps its value and a null one is cleared. A flag can be added only when the
    /// editor holds it, and one the token already holds can stay. Errors go under <c>permissions.{section}</c>.
    /// </summary>
    private static Dictionary<PermissionSection, PermissionFlag> MergePermissions(
        IReadOnlyDictionary<PermissionSection, PermissionFlag> current,
        JsonObject changes,
        AuthManager authManager,
        User editor,
        Dictionary<string, string[]> errors
    )
    {
        Dictionary<PermissionSection, PermissionFlag> merged = new(current);

        foreach (KeyValuePair<string, JsonNode?> entry in changes)
        {
            string field = "permissions." + entry.Key;

            if (!ApiSections.TryParse(entry.Key, out PermissionSection section))
            {
                errors[field] = ["Not a section."];
                continue;
            }

            PermissionFlag held = merged.GetValueOrDefault(section);

            if (!TryMergeFlags(held, entry.Value, out PermissionFlag wanted))
            {
                errors[field] = ["Must be null, or an object whose view, modify, and delete are true or false."];
                continue;
            }

            PermissionFlag lacking = wanted & ~held & ~authManager.FlagsOf(section, editor);

            if (lacking != PermissionFlag.None)
            {
                errors[field] = [LackingMessage(lacking)];
                continue;
            }

            if (wanted == PermissionFlag.None)
                merged.Remove(section);
            else
                merged[section] = wanted;
        }

        return merged;
    }

    /// <summary>A section's flags after a merge patch: null clears them, and an object sets those it names.</summary>
    /// <returns>False when the change isn't null or an object of booleans.</returns>
    private static bool TryMergeFlags(PermissionFlag held, JsonNode? change, out PermissionFlag merged)
    {
        merged = PermissionFlag.None;

        if (change is null)
            return true;

        if (change is not JsonObject flags)
            return false;

        merged = held;

        foreach (PermissionFlag flag in (ReadOnlySpan<PermissionFlag>)
            [PermissionFlag.View, PermissionFlag.Modify, PermissionFlag.Delete])
        {
            if (!flags.TryGetPropertyValue(ApiSections.NameOf(flag), out JsonNode? value))
                continue;

            switch (value?.GetValueKind())
            {
                case null:
                case JsonValueKind.False:
                    merged &= ~flag;
                    break;

                case JsonValueKind.True:
                    merged |= flag;
                    break;

                default:
                    return false;
            }
        }

        return true;
    }

    private static bool SamePermissions(
        IReadOnlyDictionary<PermissionSection, PermissionFlag> a,
        IReadOnlyDictionary<PermissionSection, PermissionFlag> b
    ) =>
        (a.Count == b.Count)
        && a.All(entry => b.TryGetValue(entry.Key, out PermissionFlag flags) && (flags == entry.Value));

    private static TokenResponse Describe(UserSession token)
    {
        TokenTerms terms = token.Terms ?? throw new InvalidOperationException("Only an /api/v1 token is described.");
        IReadOnlyDictionary<PermissionSection, PermissionFlag> own = terms.Permissions;

        return new TokenResponse(
            ApiKeys.IdOf(token),
            terms.Name,
            token.User.Username,
            ApiSections.Map((section, flag) => own.TryGetValue(section, out PermissionFlag held) && held.HasFlag(flag)),
            token.CreatedAt,
            terms.ExpiresAt,
            token.HasBeenUsed ? token.LastSeen : null,
            token.HasBeenUsed ? token.LastSeenRemoteAddress.ToString() : null
        );
    }

    private static string LackingMessage(PermissionFlag lacking) =>
        "You don't hold " + FlagNames(lacking) + " here, so the token can't either.";

    private static string FlagNames(PermissionFlag flags)
    {
        List<string> names = new(3);

        foreach (PermissionFlag flag in (ReadOnlySpan<PermissionFlag>)
            [PermissionFlag.View, PermissionFlag.Modify, PermissionFlag.Delete])
        {
            if (flags.HasFlag(flag))
                names.Add(ApiSections.NameOf(flag));
        }

        return string.Join(", ", names);
    }
}
