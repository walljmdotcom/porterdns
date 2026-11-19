#nullable enable

using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using TechnitiumLibrary.Net.Dns;

namespace DnsServerCore.Api;

/// <summary>
/// Sends one DNS-over-HTTPS query (RFC 8484) for a lookup. The library's DoH client follows redirects and resolves a
/// redirect's host itself, which would let a server Porter was pointed at send Porter on to its own web console. This
/// one connects only to the checked address and follows nothing.
/// </summary>
internal static class DohQuery
{
    private const string MediaType = "application/dns-message";
    private const int MaxMessageBytes = ushort.MaxValue;

    /// <exception cref="DohQueryException">The answer was an HTTP error, a redirect, or not a DNS message.</exception>
    public static async Task<DnsDatagram> SendAsync(
        Uri url,
        IPEndPoint endPoint,
        DnsDatagram request,
        TimeSpan timeout,
        CancellationToken cancellationToken
    )
    {
        using SocketsHttpHandler handler = new()
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            UseCookies = false,
            ConnectTimeout = timeout,
            ConnectCallback = (_, token) => ConnectAsync(endPoint, token),
        };
        using HttpClient client = new(handler) { Timeout = timeout };

        byte[] wire;
        using (MemoryStream stream = new())
        {
            request.WriteTo(stream);
            wire = stream.ToArray();
        }

        using HttpRequestMessage message = new(HttpMethod.Post, url)
        {
            Content = new ByteArrayContent(wire),
            Version = HttpVersion.Version20,
            VersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
        };
        message.Content.Headers.ContentType = new MediaTypeHeaderValue(MediaType);
        message.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(MediaType));

        using HttpResponseMessage response = await client.SendAsync(
            message,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken
        );

        int status = (int)response.StatusCode;
        if (status is >= 300 and < 400)
            throw new DohQueryException("The server answered with a redirect, which lookups don't follow.");

        if (!response.IsSuccessStatusCode)
            throw new DohQueryException("The server answered HTTP " + status + ".");

        string? mediaType = response.Content.Headers.ContentType?.MediaType;
        if (!string.Equals(mediaType, MediaType, StringComparison.OrdinalIgnoreCase))
            throw new DohQueryException("The server's answer wasn't a DNS message.");

        byte[] body = await ReadLimitedAsync(response.Content, cancellationToken);
        DnsDatagram answer;
        try
        {
            answer = DnsDatagram.ReadFrom(new MemoryStream(body));
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or EndOfStreamException
            or NotSupportedException or ArgumentException or FormatException)
        {
            throw new DohQueryException("The server's answer wasn't a DNS message.");
        }

        // The reader keeps a message it couldn't finish, and notes why, rather than throwing.
        if ((answer.ParsingException is not null) || !answer.IsResponse)
            throw new DohQueryException("The server's answer wasn't a DNS message.");

        return answer;
    }

    private static async ValueTask<Stream> ConnectAsync(IPEndPoint endPoint, CancellationToken cancellationToken)
    {
        Socket socket = new(endPoint.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(endPoint, cancellationToken);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private static async Task<byte[]> ReadLimitedAsync(HttpContent content, CancellationToken cancellationToken)
    {
        await using Stream stream = await content.ReadAsStreamAsync(cancellationToken);
        byte[] buffer = new byte[MaxMessageBytes + 1];
        int length = 0;
        while (length < buffer.Length)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(length), cancellationToken);
            if (read == 0)
                break;

            length += read;
        }

        if (length > MaxMessageBytes)
            throw new DohQueryException("The server's answer is larger than a DNS message can be.");

        return buffer[..length];
    }
}

/// <summary>A DoH answer that wasn't a DNS message. The message is written for people and safe to show.</summary>
internal sealed class DohQueryException : Exception
{
    public DohQueryException(string message)
        : base(message)
    {
    }
}
