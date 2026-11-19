using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using DnsServerCore.Api;
using DnsServerCore.Auth;
using DnsServerCore.Tests.Auth;
using Xunit;

namespace DnsServerCore.Tests.Api;

/// <summary>
/// The live stream at /api/v1/events: notices for the shell's toasts, and closing once a session ends.
/// </summary>
public sealed class EventStreamTests : IClassFixture<RunningWebService>
{
    private static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(20);

    private readonly WebServiceHarness _web;

    public EventStreamTests(RunningWebService running)
    {
        _web = running.Harness;
    }

    [Fact]
    public async Task ANotice_ReachesOnlyStreamsWhoseCallerMayViewItsSection()
    {
        string session = await _web.ConsoleSignInAsync(await _web.CreateUserAsync("sse-notice"));
        await using EventStream stream = await EventStream.OpenAsync(_web, session);
        ApiEvents events = ((IApiHost)_web.WebService).Events;

        events.PublishNotice(PermissionSection.Settings, new(NoticeLevel.Error, "settings only", null));
        events.PublishNotice(PermissionSection.Dashboard, new(NoticeLevel.Warning, "for everyone", "/console/"));

        (string name, string data) = await stream.NextEventAsync();
        Assert.Equal("notice", name);
        using JsonDocument notice = JsonDocument.Parse(data);
        Assert.Equal("warning", notice.RootElement.GetProperty("level").GetString());
        Assert.Equal("for everyone", notice.RootElement.GetProperty("message").GetString());
        Assert.Equal("/console/", notice.RootElement.GetProperty("link").GetString());
    }

    [Fact]
    public async Task TheStream_ClosesWhenItsSessionSignsOut()
    {
        string session = await _web.ConsoleSignInAsync(await _web.CreateUserAsync("sse-sign-out"));
        await using EventStream stream = await EventStream.OpenAsync(_web, session);

        (await _web.V1Async(HttpMethod.Post, "auth/sign-out", session: session)).Expect(HttpStatusCode.NoContent);

        await stream.ReadToEndAsync();
        (await _web.V1Async(HttpMethod.Get, "events", session: session)).Expect(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task TheStream_ClosesWhenAnAdminSignsTheSessionOut()
    {
        string user = await _web.CreateUserAsync("sse-admin-out");
        string session = await _web.ConsoleSignInAsync(user);
        await using EventStream stream = await EventStream.OpenAsync(_web, session);
        string id = (await _web.V1Async(HttpMethod.Get, "sessions", session: session))
            .Json.GetProperty("items")[0].GetProperty("id").GetString() ?? "";

        (await _web.V1Async(HttpMethod.Delete, "sessions/" + id, session: await _web.AdminSessionAsync()))
            .Expect(HttpStatusCode.NoContent);

        await stream.ReadToEndAsync();
    }

    [Fact]
    public async Task OpeningTheStream_LeavesTheIdleTimerAlone()
    {
        string user = await _web.CreateUserAsync("sse-idle");
        string session = await _web.ConsoleSignInAsync(user);
        UserSession stored = _web.AuthManager.Sessions.Single(
            s => (s.Type == UserSessionType.Console) && (s.User.Username == user)
        );
        DateTime idleSince = DateTime.UtcNow.AddMinutes(-10);
        (typeof(UserSession).GetField("_lastSeen", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("UserSession no longer has a _lastSeen field."))
            .SetValue(stored, idleSince);

        await using (EventStream stream = await EventStream.OpenAsync(_web, session))
            Assert.Equal(idleSince, stored.LastSeen);

        (await _web.V1Async(HttpMethod.Get, "me", session: session)).Expect(HttpStatusCode.OK);
        Assert.True(stored.LastSeen > idleSince.AddMinutes(5));
    }

    [Theory]
    [InlineData("events?topics=queries")]
    [InlineData("events?topics=notices,unknown")]
    [InlineData("events?topics=notices&topics=notices")]
    public async Task AnUnknownTopic_IsRefused(string path)
    {
        string session = await _web.ConsoleSignInAsync(await _web.CreateUserAsync("sse-topic-" + path.Length));

        (await _web.V1Async(HttpMethod.Get, path, session: session)).Expect(HttpStatusCode.BadRequest, "bad-request");
    }

    /// <summary>An open event stream, read line by line.</summary>
    private sealed class EventStream : IAsyncDisposable
    {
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
        public static async Task<EventStream> OpenAsync(WebServiceHarness web, string session)
        {
            HttpClient client = new(new SocketsHttpHandler { UseCookies = false }) { BaseAddress = web.BaseAddress };
            using HttpRequestMessage request = new(HttpMethod.Get, "api/v1/events?topics=notices");
            request.Headers.Add("Cookie", WebServiceHarness.ConsoleCookie + "=" + session);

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

        /// <summary>The next event's name and data, skipping comments.</summary>
        public async Task<(string Name, string Data)> NextEventAsync()
        {
            string? name = null;
            string? data = null;

            while (true)
            {
                string line = await ReadLineAsync() ?? throw new InvalidOperationException("The stream closed.");

                if (line.StartsWith("event: ", StringComparison.Ordinal))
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
}
