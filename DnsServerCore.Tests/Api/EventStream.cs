using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using DnsServerCore.Tests.Auth;
using Xunit;

namespace DnsServerCore.Tests.Api;

/// <summary>An open /api/v1/events stream of notices, read line by line.</summary>
internal sealed class EventStream : IAsyncDisposable
{
    private static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(20);

    private readonly HttpClient _client;
    private readonly HttpResponseMessage _response;
    private readonly StreamReader _reader;

    private EventStream(HttpClient client, HttpResponseMessage response, StreamReader reader)
    {
        _client = client;
        _response = response;
        _reader = reader;
    }

    /// <summary>Opens the stream and waits for the line the server writes once it has subscribed.</summary>
    /// <param name="lastEventId">The id a reconnecting browser sends, of the last event it saw.</param>
    public static async Task<EventStream> OpenAsync(
        WebServiceHarness web,
        string session,
        string topics = "notices",
        string? lastEventId = null
    )
    {
        HttpClient client = new(new SocketsHttpHandler { UseCookies = false }) { BaseAddress = web.BaseAddress };
        using HttpRequestMessage request = new(HttpMethod.Get, "api/v1/events?topics=" + topics);
        request.Headers.Add("Cookie", WebServiceHarness.ConsoleCookie + "=" + session);
        if (lastEventId is not null)
            request.Headers.Add("Last-Event-ID", lastEventId);

        HttpResponseMessage response = await client.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            TestContext.Current.CancellationToken
        );
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);

        StreamReader reader = new(await response.Content.ReadAsStreamAsync(TestContext.Current.CancellationToken));
        EventStream stream = new(client, response, reader);
        Assert.Equal(": connected", await stream.ReadLineAsync());
        return stream;
    }

    /// <summary>The id line of the event read last, or of one before it when that one had none.</summary>
    public string? LastId { get; private set; }

    /// <summary>The next event's name and data, skipping comments.</summary>
    public async Task<(string Name, string Data)> NextEventAsync()
    {
        string? name = null;
        string? data = null;

        while (true)
        {
            string line = await ReadLineAsync() ?? throw new InvalidOperationException("The stream closed.");

            if (line.StartsWith("id: ", StringComparison.Ordinal))
                LastId = line["id: ".Length..];
            else if (line.StartsWith("event: ", StringComparison.Ordinal))
                name = line["event: ".Length..];
            else if (line.StartsWith("data: ", StringComparison.Ordinal))
                data = line["data: ".Length..];
            else if ((line.Length == 0) && (name is not null) && (data is not null))
                return (name, data);
        }
    }

    /// <summary>Reads until the server closes the stream, which must happen before the read timeout.</summary>
    public async Task ReadToEndAsync()
    {
        using CancellationTokenSource timeout = StartTimeout();
        while (await _reader.ReadLineAsync(timeout.Token) is not null)
        {
        }
    }

    public ValueTask DisposeAsync()
    {
        _reader.Dispose();
        _response.Dispose();
        _client.Dispose();
        return ValueTask.CompletedTask;
    }

    private async Task<string?> ReadLineAsync()
    {
        using CancellationTokenSource timeout = StartTimeout();
        return await _reader.ReadLineAsync(timeout.Token);
    }

    private static CancellationTokenSource StartTimeout()
    {
        CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(
            TestContext.Current.CancellationToken
        );
        timeout.CancelAfter(ReadTimeout);
        return timeout;
    }
}
