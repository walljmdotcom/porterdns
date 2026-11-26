using System;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using DnsServerCore.Api;
using TechnitiumLibrary.Net.Dns;
using TechnitiumLibrary.Net.Dns.ResourceRecords;
using Xunit;

namespace DnsServerCore.Tests.Api;

/// <summary>
/// The lookup's own DNS-over-HTTPS sender: it connects only to the address it was given, whatever the URL's host,
/// and follows no redirect. The tests speak plain HTTP, since a TLS server needs a certificate with a private key.
/// </summary>
public sealed class DohQueryTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task AnAnswer_IsReadFromTheGivenAddress_WhateverTheUrlsHost()
    {
        DnsDatagram request = Request("pinned.example");
        DnsARecordData address = new(IPAddress.Parse("192.0.2.1"));
        DnsDatagram answer = new(
            0, true, DnsOpcode.StandardQuery, false, false, true, true, false, false, DnsResponseCode.NoError,
            request.Question,
            [new DnsResourceRecord("pinned.example", DnsResourceRecordType.A, DnsClass.IN, 60, address)]
        );
        using OneShotHttpServer server = new("200 OK", "application/dns-message", Wire(answer));

        Uri url = new($"http://doh.invalid:{server.EndPoint.Port}/dns-query");
        DnsDatagram response = await DohQuery.SendAsync(url, server.EndPoint, request, Timeout, Cancel);

        Assert.Equal("192.0.2.1", Assert.Single(response.Answer).RDATA.ToString());
        string sent = await server.RequestAsync;
        Assert.StartsWith("POST /dns-query HTTP/1.1", sent, StringComparison.Ordinal);
        Assert.Contains("Host: doh.invalid:" + server.EndPoint.Port, sent, StringComparison.Ordinal);
        Assert.Contains("application/dns-message", sent, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ARedirect_IsNotFollowed()
    {
        using TcpListener elsewhere = new(IPAddress.Loopback, 0);
        elsewhere.Start();
        int elsewherePort = ((IPEndPoint)elsewhere.LocalEndpoint).Port;
        using OneShotHttpServer server = new(
            "302 Found",
            null,
            [],
            $"Location: http://127.0.0.1:{elsewherePort}/api/v1/me\r\n"
        );

        Uri url = new($"http://127.0.0.1:{server.EndPoint.Port}/dns-query");
        DohQueryException failure = await Assert.ThrowsAsync<DohQueryException>(
            () => DohQuery.SendAsync(url, server.EndPoint, Request("redirect.example"), Timeout, Cancel)
        );

        Assert.Contains("redirect", failure.Message, StringComparison.Ordinal);
        Assert.False(elsewhere.Pending());
    }

    [Theory]
    [InlineData("500 Internal Server Error", "application/dns-message", "HTTP 500")]
    [InlineData("200 OK", "text/html", "wasn't a DNS message")]
    [InlineData("200 OK", "application/dns-message", "wasn't a DNS message")]
    public async Task AnAnswerThatIsntADnsMessage_IsAFailureWithItsReason(string status, string type, string reason)
    {
        using OneShotHttpServer server = new(status, type, "<html>nope</html>"u8.ToArray());

        Uri url = new($"http://127.0.0.1:{server.EndPoint.Port}/dns-query");
        DohQueryException failure = await Assert.ThrowsAsync<DohQueryException>(
            () => DohQuery.SendAsync(url, server.EndPoint, Request("bad.example"), Timeout, Cancel)
        );

        Assert.Contains(reason, failure.Message, StringComparison.Ordinal);
    }

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static DnsDatagram Request(string name) =>
        new(
            0, false, DnsOpcode.StandardQuery, false, false, true, false, false, false, DnsResponseCode.NoError,
            [new DnsQuestionRecord(name, DnsResourceRecordType.A, DnsClass.IN)]
        );

    private static byte[] Wire(DnsDatagram datagram)
    {
        using MemoryStream stream = new();
        datagram.WriteTo(stream);
        return stream.ToArray();
    }

    /// <summary>Answers one HTTP/1.1 request on a loopback port with a fixed response and keeps the request.</summary>
    private sealed class OneShotHttpServer : IDisposable
    {
        private readonly TcpListener _listener;

        public OneShotHttpServer(string status, string? contentType, byte[] body, string extraHeaders = "")
        {
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            EndPoint = (IPEndPoint)_listener.LocalEndpoint;
            RequestAsync = ServeAsync(status, contentType, body, extraHeaders);
        }

        public IPEndPoint EndPoint { get; }

        public Task<string> RequestAsync { get; }

        public void Dispose()
        {
            _listener.Stop();
            _listener.Dispose();
        }

        private async Task<string> ServeAsync(string status, string? contentType, byte[] body, string extraHeaders)
        {
            using TcpClient client = await _listener.AcceptTcpClientAsync(Cancel);
            NetworkStream stream = client.GetStream();
            byte[] buffer = new byte[8192];
            StringBuilder received = new();

            // Reads the head and the body it declares, so closing leaves nothing unread to reset the connection.
            while (!Complete(received.ToString()))
            {
                int read = await stream.ReadAsync(buffer, Cancel);
                if (read == 0)
                    break;

                received.Append(Encoding.Latin1.GetString(buffer, 0, read));
            }

            string head = "HTTP/1.1 " + status + "\r\n"
                + (contentType is null ? "" : "Content-Type: " + contentType + "\r\n")
                + extraHeaders
                + "Content-Length: " + body.Length + "\r\nConnection: close\r\n\r\n";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(head), Cancel);
            await stream.WriteAsync(body, Cancel);
            return received.ToString();
        }

        private static bool Complete(string request)
        {
            int end = request.IndexOf("\r\n\r\n", StringComparison.Ordinal);
            if (end < 0)
                return false;

            const string LengthHeader = "\r\nContent-Length: ";
            int header = request.IndexOf(LengthHeader, StringComparison.OrdinalIgnoreCase);
            if ((header < 0) || (header > end))
                return true;

            int start = header + LengthHeader.Length;
            ReadOnlySpan<char> digits = request.AsSpan(start, request.IndexOf('\r', start) - start);
            int length = int.Parse(digits, CultureInfo.InvariantCulture);
            return request.Length - (end + 4) >= length;
        }
    }
}
