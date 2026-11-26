#nullable enable

using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Net.Http.Headers;

namespace DnsServerCore.Api;

/// <summary>Reads text sent as a request body or an uploaded file: strict UTF-8, a BOM dropped, a size cap.</summary>
internal static class ApiText
{
    private static readonly UTF8Encoding StrictUtf8 = new(
        encoderShouldEmitUTF8Identifier: false,
        throwOnInvalidBytes: true
    );

    /// <summary>Whether the request's media type is one of <paramref name="mediaTypes"/>.</summary>
    public static bool HasMediaType(HttpRequest request, ReadOnlySpan<string> mediaTypes)
    {
        if (!MediaTypeHeaderValue.TryParse(request.ContentType, out MediaTypeHeaderValue? mediaType))
            return false;

        foreach (string candidate in mediaTypes)
        {
            if (mediaType.MediaType.Equals(candidate, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    /// <summary>
    /// Reads a body of at most <paramref name="maxBytes"/>. Ends the request with 415 for another media type, 413
    /// when it is larger, and 400 when it isn't UTF-8.
    /// </summary>
    /// <param name="mediaTypeTitle">The 415's title, naming the media types taken.</param>
    /// <param name="what">What the body holds, for the 400, such as "The config".</param>
    public static async Task<string> ReadBodyAsync(
        HttpContext context,
        string[] mediaTypes,
        int maxBytes,
        string mediaTypeTitle,
        string what,
        CancellationToken cancellationToken
    )
    {
        HttpRequest request = context.Request;

        if (!HasMediaType(request, mediaTypes))
            throw new ApiProblemException(ApiProblem.UnsupportedMediaType(mediaTypeTitle));

        if (request.ContentLength > maxBytes)
            throw new ApiProblemException(ApiProblem.TooLarge());

        IHttpMaxRequestBodySizeFeature? bodyLimit = context.Features.Get<IHttpMaxRequestBodySizeFeature>();
        if (bodyLimit is { IsReadOnly: false })
            bodyLimit.MaxRequestBodySize = maxBytes;

        return await ReadAsync(request.Body, maxBytes, what, cancellationToken);
    }

    /// <summary>
    /// Reads at most <paramref name="maxBytes"/> of UTF-8 text from <paramref name="stream"/>. Ends the request with
    /// 413 when there is more, and 400 when it isn't UTF-8.
    /// </summary>
    public static async Task<string> ReadAsync(
        Stream stream,
        int maxBytes,
        string what,
        CancellationToken cancellationToken
    )
    {
        using MemoryStream body = new();
        byte[] buffer = new byte[16 * 1024];
        int read;
        while ((read = await stream.ReadAsync(buffer, cancellationToken)) > 0)
        {
            if (body.Length + read > maxBytes)
                throw new ApiProblemException(ApiProblem.TooLarge());

            await body.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
        }

        ReadOnlySpan<byte> bytes = body.GetBuffer().AsSpan(0, (int)body.Length);
        if (bytes.StartsWith(Encoding.UTF8.Preamble))
            bytes = bytes[Encoding.UTF8.Preamble.Length..];

        try
        {
            return StrictUtf8.GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            throw new ApiProblemException(ApiProblem.BadRequest(what + " isn't UTF-8 text."));
        }
    }
}
