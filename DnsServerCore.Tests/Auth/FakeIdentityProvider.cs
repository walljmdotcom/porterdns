using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using DnsServerCore.Tests.EndToEnd;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace DnsServerCore.Tests.Auth;

/// <summary>
/// An OpenID Connect provider on a loopback port: a discovery document, a key set with one RSA key, and a token
/// endpoint that hands back whatever ID token the test set last. It has no authorize page, since the test plays
/// the browser and posts the callback itself.
/// </summary>
internal sealed class FakeIdentityProvider : IAsyncDisposable
{
    public const string ClientId = "porter-tests";
    public const string ClientSecret = "porter-tests-secret";

    private const string KeyId = "test-key";
    private const int StartAttempts = 5;

    private readonly WebApplication _app;
    private readonly RSA _key;
    private string _nextIdToken = "";
    private int _tokenRequests;

    private FakeIdentityProvider(WebApplication app, RSA key, Uri authority)
    {
        _app = app;
        _key = key;
        Authority = authority;
    }

    /// <summary>The provider's base address, which is also its issuer.</summary>
    public Uri Authority { get; }

    public string Issuer => Authority.AbsoluteUri;

    public Uri AuthorizeEndpoint => new(Authority, "authorize");

    public int TokenRequests => Volatile.Read(ref _tokenRequests);

    /// <summary>The ID token the token endpoint returns for the next code it redeems.</summary>
    public string NextIdToken
    {
        get => Volatile.Read(ref _nextIdToken);
        set => Volatile.Write(ref _nextIdToken, value);
    }

    public static async Task<FakeIdentityProvider> StartAsync()
    {
        for (int attempt = 1; ; attempt++)
        {
            string port = LoopbackPorts.Free().ToString(CultureInfo.InvariantCulture);
            Uri authority = new("http://127.0.0.1:" + port + "/");
            RSA key = RSA.Create(2048);

            WebApplicationBuilder builder = WebApplication.CreateBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.UseUrls(authority.AbsoluteUri);
            WebApplication app = builder.Build();

            FakeIdentityProvider provider = new(app, key, authority);
            provider.MapEndpoints();

            try
            {
                await app.StartAsync();
                return provider;
            }
            catch (IOException ex) when (ex.InnerException is SocketException && attempt < StartAttempts)
            {
                // Another socket took the picked port between the check and the bind.
                await provider.DisposeAsync();
            }
        }
    }

    /// <summary>An ID token for one sign-in. Defaults make a token the web service should accept.</summary>
    public string CreateIdToken(
        string nonce,
        string subject = "sub-oidc",
        RSA? signingKey = null,
        string? audience = null,
        string? issuer = null,
        DateTime? expires = null
    )
    {
        DateTime now = DateTime.UtcNow;
        DateTime expiry = expires ?? now.AddMinutes(5);
        DateTime issuedAt = expiry < now ? expiry.AddMinutes(-10) : now;

        SecurityTokenDescriptor descriptor = new()
        {
            Issuer = issuer ?? Issuer,
            Audience = audience ?? ClientId,
            IssuedAt = issuedAt,
            NotBefore = issuedAt,
            Expires = expiry,
            Claims = new Dictionary<string, object>
            {
                ["sub"] = subject,
                ["nonce"] = nonce,
                ["email"] = subject + "@example.test",
                ["preferred_username"] = subject,
                ["name"] = "OIDC User",
            },
            SigningCredentials = new SigningCredentials(
                new RsaSecurityKey(signingKey ?? _key) { KeyId = KeyId },
                SecurityAlgorithms.RsaSha256
            ),
        };

        return new JsonWebTokenHandler().CreateToken(descriptor);
    }

    public async ValueTask DisposeAsync()
    {
        await _app.DisposeAsync();
        _key.Dispose();
    }

    private void MapEndpoints()
    {
        _app.MapGet("/.well-known/openid-configuration", () => Results.Content(
            $$"""
            {
              "issuer": "{{Issuer}}",
              "authorization_endpoint": "{{AuthorizeEndpoint.AbsoluteUri}}",
              "token_endpoint": "{{new Uri(Authority, "token").AbsoluteUri}}",
              "jwks_uri": "{{new Uri(Authority, "jwks").AbsoluteUri}}",
              "response_types_supported": ["code"],
              "subject_types_supported": ["public"],
              "id_token_signing_alg_values_supported": ["RS256"]
            }
            """,
            "application/json"
        ));

        _app.MapGet("/jwks", () =>
        {
            RSAParameters parameters = _key.ExportParameters(false);
            string modulus = Base64UrlEncoder.Encode(parameters.Modulus);
            string exponent = Base64UrlEncoder.Encode(parameters.Exponent);

            return Results.Content(
                $$"""
                {
                  "keys": [
                    {
                      "kty": "RSA",
                      "use": "sig",
                      "alg": "RS256",
                      "kid": "{{KeyId}}",
                      "n": "{{modulus}}",
                      "e": "{{exponent}}"
                    }
                  ]
                }
                """,
                "application/json"
            );
        });

        _app.MapPost("/token", () =>
        {
            Interlocked.Increment(ref _tokenRequests);

            return Results.Content(
                $$"""
                {"access_token": "access", "token_type": "Bearer", "expires_in": 300, "id_token": "{{NextIdToken}}"}
                """,
                "application/json"
            );
        });
    }
}
