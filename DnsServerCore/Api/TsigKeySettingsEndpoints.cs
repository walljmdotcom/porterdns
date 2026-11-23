#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DnsServerCore.Dns;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using TechnitiumLibrary.Net.Dns;
using TechnitiumLibrary.Net.Dns.ResourceRecords;

namespace DnsServerCore.Api;

/// <param name="Algorithm">The algorithm's DNS name, such as hmac-sha256.</param>
internal sealed record TsigKeyResponse(string Name, string Algorithm, bool SecretSet);

internal sealed record TsigKeysResponse(IReadOnlyList<TsigKeyResponse> Keys);

/// <summary>A secret the server made, shown in the response to the PUT that made it and never again.</summary>
internal sealed record GeneratedSecretResponse(string Name, string Secret);

internal sealed record TsigKeysReplacedResponse(
    IReadOnlyList<TsigKeyResponse> Keys,
    IReadOnlyList<GeneratedSecretResponse> GeneratedSecrets
);

/// <param name="Secret">
/// Base64. Absent or null keeps the stored secret of a key with this name, or makes a new random one.
/// </param>
internal sealed record TsigKeyRequest(string? Name, string? Algorithm, string? Secret);

internal sealed record TsigKeysRequest(IReadOnlyList<TsigKeyRequest?>? Keys);

/// <summary>
/// /api/v1/settings/tsig-keys: the shared secrets zone transfers, NOTIFY, and dynamic updates are signed with.
/// Secrets are write-only: a GET says whether each is set, and a PUT returns only the secrets it generated, once.
/// A field error in a key is reported under its index, such as <c>keys[0].name</c>.
/// </summary>
internal sealed class TsigKeySettingsEndpoints
{
    private const int MaxLength = 255;

    /// <summary>The algorithms keys may use; GSS-TSIG needs Kerberos, which the server doesn't do.</summary>
    private static readonly string[] Algorithms =
    [
        "hmac-md5",
        "hmac-md5.sig-alg.reg.int",
        "hmac-sha1",
        "hmac-sha224",
        "hmac-sha256",
        "hmac-sha256-128",
        "hmac-sha384",
        "hmac-sha384-192",
        "hmac-sha512",
        "hmac-sha512-256",
    ];

    private readonly SettingsStore _store;

    private TsigKeySettingsEndpoints(SettingsStore store)
    {
        _store = store;
    }

    public static void Map(RouteGroupBuilder settings, SettingsStore store)
    {
        TsigKeySettingsEndpoints endpoints = new(store);
        settings.MapGet("/tsig-keys", endpoints.Get);
        settings.MapPut("/tsig-keys", endpoints.ReplaceAsync);
    }

    private IResult Get() => ApiJson.Ok(new TsigKeysResponse(Describe(_store.Server)));

    private async Task<IResult> ReplaceAsync(HttpContext context, CancellationToken cancellationToken)
    {
        TsigKeysRequest body = await ApiJson.ReadBodyAsync<TsigKeysRequest>(context.Request, cancellationToken);

        await _store.Gate.WaitAsync(cancellationToken);
        try
        {
            FieldErrors errors = new();
            DnsServer server = _store.Server;
            IReadOnlyDictionary<string, TsigKey> stored = server.TsigKeys ?? new Dictionary<string, TsigKey>();
            Dictionary<string, TsigKey> keys = new(StringComparer.Ordinal);
            List<GeneratedSecretResponse> generated = [];

            if (body.Keys is null)
                errors.Add("keys", FieldErrors.Required);
            else if (body.Keys.Count > FieldErrors.MaxListLength)
                errors.Add("keys", "List at most 255 keys.");
            else
            {
                for (int i = 0; i < body.Keys.Count; i++)
                    ReadKey(body.Keys[i], "keys[" + i.ToString(CultureInfo.InvariantCulture) + "]");
            }

            if (errors.Any)
                return errors.ToProblem();

            server.TsigKeys = keys;
            await _store.SavedAsync(context, "TSIG key");
            return ApiJson.Ok(new TsigKeysReplacedResponse(Describe(server), generated));

            void ReadKey(TsigKeyRequest? key, string at)
            {
                if (key is null)
                {
                    errors.Add(at, FieldErrors.Required);
                    return;
                }

                string? name = ReadName(key.Name, at + ".name", errors);
                string? algorithm = key.Algorithm?.Trim().ToLowerInvariant();
                if (algorithm is null)
                    errors.Add(at + ".algorithm", FieldErrors.Required);
                else if (!Algorithms.Contains(algorithm, StringComparer.Ordinal))
                    errors.Add(at + ".algorithm", "Must be one of " + string.Join(", ", Algorithms) + ".");

                if ((key.Secret is not null) && !IsSecret(key.Secret))
                    errors.Add(at + ".secret", "Enter the secret in base64, of at most 255 characters.");

                if ((name is null) || (algorithm is null) || errors.Has(at + ".algorithm")
                    || errors.Has(at + ".secret"))
                {
                    return;
                }

                // The engine knows MD5 only by its full name when it makes a secret.
                if (algorithm == "hmac-md5")
                    algorithm = DnsTSIGRecordData.ALGORITHM_NAME_HMAC_MD5;

                if (keys.ContainsKey(name))
                {
                    errors.Add(at + ".name", "Another key has this name.");
                    return;
                }

                if (key.Secret is not null)
                {
                    keys[name] = new TsigKey(name, key.Secret, algorithm);
                }
                else if (stored.TryGetValue(name, out TsigKey? existing))
                {
                    keys[name] = new TsigKey(name, existing.SharedSecret, algorithm);
                }
                else
                {
                    TsigKey made = new(name, algorithm);
                    keys[name] = made;
                    generated.Add(new GeneratedSecretResponse(name, made.SharedSecret));
                }
            }
        }
        finally
        {
            _store.Gate.Release();
        }
    }

    private static List<TsigKeyResponse> Describe(DnsServer server) =>
        [.. (server.TsigKeys ?? new Dictionary<string, TsigKey>())
            .OrderBy(static key => key.Key, StringComparer.Ordinal)
            .Select(static key => new TsigKeyResponse(
                key.Key,
                key.Value.AlgorithmName,
                !string.IsNullOrEmpty(key.Value.SharedSecret)
            ))];

    /// <summary>A domain name, in punycode and lowercase, without the trailing dot.</summary>
    private static string? ReadName(string? value, string field, FieldErrors errors)
    {
        string name = (value ?? "").Trim().TrimEnd('.').ToLowerInvariant();
        if (name.Length == 0)
        {
            errors.Add(field, FieldErrors.Required);
            return null;
        }

        try
        {
            if (DnsClient.IsDomainNameUnicode(name))
                name = DnsClient.ConvertDomainNameToAscii(name);
        }
        catch (ArgumentException)
        {
            name = "";
        }

        if ((name.Length is 0 or > MaxLength) || !DnsClient.IsDomainNameValid(name))
        {
            errors.Add(field, "Enter a key name such as transfer-key or transfer.home.");
            return null;
        }

        return name;
    }

    private static bool IsSecret(string secret)
    {
        if (secret.Length is 0 or > MaxLength)
            return false;

        Span<byte> buffer = stackalloc byte[MaxLength];
        return Convert.TryFromBase64String(secret, buffer, out int written) && (written > 0);
    }
}
