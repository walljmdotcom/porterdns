#nullable enable

using System;
using System.Globalization;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Primitives;
using TechnitiumLibrary.Net.Dns;

namespace DnsServerCore.Api;

/// <summary>Reads /api/v1 query parameters, ending the request with a 400 when one is malformed.</summary>
internal static class ApiQuery
{
    public const int DefaultLimit = 100;
    public const int MaxLimit = 1000;

    /// <summary>A query parameter given once, or null when absent. Given twice is a 400.</summary>
    public static string? Single(IQueryCollection query, string name)
    {
        if (!query.TryGetValue(name, out StringValues values) || (values.Count == 0))
            return null;

        if (values.Count > 1)
            throw new ApiProblemException(ApiProblem.BadRequest(name + " was given more than once."));

        return values[0];
    }

    /// <summary>A keyset page's size from <c>limit</c>: <see cref="DefaultLimit"/> when absent.</summary>
    public static int Limit(IQueryCollection query)
    {
        if (Single(query, "limit") is not string text)
            return DefaultLimit;

        if (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out int limit)
            || (limit < 1) || (limit > MaxLimit))
        {
            throw new ApiProblemException(
                ApiProblem.BadRequest("limit must be a whole number from 1 to " + MaxLimit + ".")
            );
        }

        return limit;
    }
}

/// <summary>Domain names as /api/v1 writes them: lowercase, punycode, and without the trailing dot.</summary>
internal static class ApiDomainName
{
    /// <summary>
    /// Normalizes a name a person typed: trims it, drops one trailing dot, and converts Unicode to punycode. A lone
    /// dot or empty text is the root, written as an empty string.
    /// </summary>
    /// <returns>Whether the text is a domain name.</returns>
    public static bool TryNormalize(string text, out string name)
    {
        name = "";
        string trimmed = text.Trim();
        if (trimmed.EndsWith('.'))
            trimmed = trimmed[..^1];

        if (DnsClient.IsDomainNameUnicode(trimmed))
        {
            try
            {
                trimmed = DnsClient.ConvertDomainNameToAscii(trimmed);
            }
            catch (ArgumentException)
            {
                return false;
            }
        }

        trimmed = trimmed.ToLowerInvariant();
        if (!DnsClient.IsDomainNameValid(trimmed))
            return false;

        name = trimmed;
        return true;
    }
}
