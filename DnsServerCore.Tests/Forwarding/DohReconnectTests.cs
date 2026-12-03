using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using TechnitiumLibrary.Net.Dns;
using TechnitiumLibrary.Net.Dns.ClientConnection;
using TechnitiumLibrary.Net.Dns.ResourceRecords;
using Xunit;

namespace DnsServerCore.Tests.Forwarding;

/// <summary>
/// A DNS-over-HTTPS forwarder whose server closes the connection a query went out on, before answering: the query
/// goes once more, on a new connection. The tests speak plain HTTP, which .NET sends as HTTP/1.1, since a TLS server
/// needs a certificate with a private key; a connection closed before any answer fails the same way under HTTP/2.
/// </summary>
public sealed class DohReconnectTests
{
    private const int TimeoutMs = 5000;

    // Connections the server closes before answering, the retries asked for, whether an answer comes back, and the
    // connections the client opened.
    public static TheoryData<int, int, bool, int> Cases => new()
    {
        { 0, 1, true, 1 },
        { 1, 1, true, 2 },
        { 1, 2, true, 2 },
        { int.MaxValue, 1, false, 2 },
        { int.MaxValue, 2, false, 2 },
    };

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task AConnectionClosedBeforeTheAnswer_IsTriedOnceMoreOnANewOne(
        int closed,
        int retries,
        bool answered,
        int connections
    )
    {
        await using DohServer server = new(index => index < closed ? Reply.Close : Reply.Answer);
        await using HttpsClientConnection connection = new(server.Address, null);

        Task<DnsDatagram> query = connection.QueryAsync(Request(), TimeoutMs, retries, Cancel);

        if (answered)
        {
            DnsDatagram response = await query;
            Assert.Equal("192.0.2.1", Assert.Single(response.Answer).RDATA.ToString());
        }
        else
        {
            HttpRequestException failure = await Assert.ThrowsAsync<HttpRequestException>(() => query);
            Assert.Equal(HttpRequestError.ResponseEnded, failure.HttpRequestError);
        }

        Assert.Equal(connections, server.Connections);
    }

    [Fact]
    public async Task AnHttpError_IsNotTriedAgain()
    {
        await using DohServer server = new(_ => Reply.ServerError);
        await using HttpsClientConnection connection = new(server.Address, null);

        HttpRequestException failure = await Assert.ThrowsAsync<HttpRequestException>(
            () => connection.QueryAsync(Request(), TimeoutMs, 1, Cancel)
        );

        Assert.Equal(HttpStatusCode.InternalServerError, failure.StatusCode);
        Assert.Equal(1, server.Connections);
    }

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static DnsDatagram Request() =>
        new(
            0, false, DnsOpcode.StandardQuery, false, false, true, false, false, false, DnsResponseCode.NoError,
            [new DnsQuestionRecord("reconnect.example", DnsResourceRecordType.A, DnsClass.IN)]
        );

    private enum Reply
    {
        Answer,
        Close,
        ServerError,
    }

    /// <summary>
    /// A plain HTTP DNS-over-HTTPS server on a loopback port. Each connection's replies are picked by the order it was
    /// accepted in, counting from zero.
    /// </summary>
    private sealed class DohServer : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly Func<int, Reply> _reply;
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _accepting;
        private int _connections;

        public DohServer(Func<int, Reply> reply)
        {
            _reply = reply;
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            int port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            Address = new NameServerAddress(new Uri("http://127.0.0.1:" + port + "/dns-query"));
            _accepting = AcceptAsync();
        }

        public NameServerAddress Address { get; }

        public int Connections => Volatile.Read(ref _connections);

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            await _accepting;
            _listener.Stop();
            _listener.Dispose();
            _stop.Dispose();
        }

        private async Task AcceptAsync()
        {
            List<Task> serving = [];
            try
            {
                while (true)
                {
                    TcpClient client = await _listener.AcceptTcpClientAsync(_stop.Token);
                    int index = Interlocked.Increment(ref _connections) - 1;
                    serving.Add(ServeAsync(client, _reply(index)));
                }
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested)
            {
                // Stopped.
            }

            await Task.WhenAll(serving);
        }

        private async Task ServeAsync(TcpClient client, Reply reply)
        {
            using (client)
            {
                NetworkStream stream = client.GetStream();
                byte[] buffer = new byte[4096];
                try
                {
                    while (await ReadRequestAsync(stream, buffer) is byte[] body)
                    {
                        switch (reply)
                        {
                            case Reply.Close:
                                return;

                            case Reply.ServerError:
                                await WriteAsync(stream, "500 Internal Server Error", []);
                                return;

                            default:
                                await WriteAsync(stream, "200 OK", Answer(body));
                                break;
                        }
                    }
                }
                catch (OperationCanceledException) when (_stop.IsCancellationRequested)
                {
                    // Stopped while the client kept the connection open.
                }
                catch (IOException)
                {
                    // The client reset the connection as it closed.
                }
            }
        }

        /// <summary>The next request's body, or null once the client closes the connection.</summary>
        private async Task<byte[]?> ReadRequestAsync(NetworkStream stream, byte[] buffer)
        {
            using MemoryStream received = new();
            while (true)
            {
                int read = await stream.ReadAsync(buffer, _stop.Token);
                if (read == 0)
                    return null;

                await received.WriteAsync(buffer.AsMemory(0, read), _stop.Token);
                byte[]? body = BodyOf(received.GetBuffer().AsSpan(0, (int)received.Length));
                if (body is not null)
                    return body;
            }
        }

        /// <summary>The body of a whole request, or null while some of it is still to come.</summary>
        private static byte[]? BodyOf(ReadOnlySpan<byte> request)
        {
            int end = request.IndexOf("\r\n\r\n"u8);
            if (end < 0)
                return null;

            string head = Encoding.Latin1.GetString(request[..end]);
            const string LengthHeader = "\r\nContent-Length: ";
            int header = head.IndexOf(LengthHeader, StringComparison.OrdinalIgnoreCase);
            int length = 0;
            if (header >= 0)
            {
                int start = header + LengthHeader.Length;
                int stop = head.IndexOf('\r', start);
                length = int.Parse(head.AsSpan(start, (stop < 0 ? head.Length : stop) - start), CultureInfo.InvariantCulture);
            }

            ReadOnlySpan<byte> body = request[(end + 4)..];
            return body.Length >= length ? body[..length].ToArray() : null;
        }

        private static byte[] Answer(byte[] body)
        {
            DnsDatagram request;
            using (MemoryStream wire = new(body, false))
                request = DnsDatagram.ReadFrom(wire);

            DnsDatagram answer = new(
                request.Identifier, true, DnsOpcode.StandardQuery, false, false, true, true, false, false,
                DnsResponseCode.NoError,
                request.Question,
                [
                    new DnsResourceRecord(
                        request.Question[0].Name,
                        DnsResourceRecordType.A,
                        DnsClass.IN,
                        60,
                        new DnsARecordData(IPAddress.Parse("192.0.2.1"))
                    ),
                ]
            );

            using MemoryStream reply = new();
            answer.WriteTo(reply);
            return reply.ToArray();
        }

        private async Task WriteAsync(NetworkStream stream, string status, byte[] body)
        {
            string head = "HTTP/1.1 " + status + "\r\nContent-Type: application/dns-message\r\nContent-Length: "
                + body.Length.ToString(CultureInfo.InvariantCulture) + "\r\n\r\n";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(head), _stop.Token);
            await stream.WriteAsync(body, _stop.Token);
        }
    }
}
