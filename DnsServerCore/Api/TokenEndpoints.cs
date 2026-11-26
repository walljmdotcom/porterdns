#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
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
/// view to list and administration: delete to revoke.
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
        string? name = body.Name?.Trim();

        if (string.IsNullOrEmpty(name))
            errors["name"] = ["Enter a name."];
        else if (name.Length > 255)
            errors["name"] = ["Use at most 255 characters."];

        if ((body.ExpiresAt is DateTime expiresAt) && (expiresAt <= DateTime.UtcNow))
            errors["expiresAt"] = ["Must be in the future."];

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
                    errors[field] = ["You don't hold " + FlagNames(lacking) + " here, so the token can't either."];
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

    /// <summary>Revokes a token. Takes effect on its next request.</summary>
    private async Task<IResult> RevokeAsync(HttpContext context, string id)
    {
        UserSession caller = ApiCaller.Require(context);
        AuthManager authManager = _host.AuthManager;
        bool everyone = authManager.IsPermitted(PermissionSection.Administration, caller, PermissionFlag.Delete);

        UserSession? token = ScopedTokens(authManager).FirstOrDefault(token =>
            (everyone || caller.User.Equals(token.User))
            && string.Equals(ApiKeys.IdOf(token), id, StringComparison.Ordinal)
        );

        if (token is null)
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

    private static TokenResponse Describe(UserSession token)
    {
        IReadOnlyDictionary<PermissionSection, PermissionFlag> own = token.TokenPermissions;

        return new TokenResponse(
            ApiKeys.IdOf(token),
            token.TokenName,
            token.User.Username,
            ApiSections.Map((section, flag) => own.TryGetValue(section, out PermissionFlag held) && held.HasFlag(flag)),
            token.CreatedAt,
            token.ExpiresAt,
            token.HasBeenUsed ? token.LastSeen : null,
            token.HasBeenUsed ? token.LastSeenRemoteAddress.ToString() : null
        );
    }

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
