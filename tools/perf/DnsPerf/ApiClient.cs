using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace DnsPerf;

/// <summary>
/// An admin session on the server's web UI on 127.0.0.1, for runs that read or change something through /api/v1.
/// </summary>
internal sealed class ApiClient : IDisposable
{
    private static readonly Uri SignInPath = new("/api/v1/auth/local", UriKind.Relative);
    private static readonly Uri LoggingPath = new("/api/v1/settings/logging", UriKind.Relative);
    private static readonly Uri ListsPath = new("/api/v1/blocking/lists", UriKind.Relative);
    private static readonly Uri UpdateListsPath = new("/api/v1/blocking/lists/update", UriKind.Relative);

    private readonly HttpClient _http;

    private ApiClient(HttpClient http)
    {
        _http = http;
    }

    /// <summary>Signs in as admin on the web UI at <paramref name="webPort"/> on 127.0.0.1.</summary>
    public static async Task<ApiClient> SignInAsync(int webPort, string password, CancellationToken cancellationToken)
    {
        string origin = $"http://127.0.0.1:{webPort}";

        // The session cookie is Secure, which a cookie container won't send back over plain HTTP, so it's carried
        // by hand.
        HttpClient http = new(new SocketsHttpHandler { UseCookies = false })
        {
            BaseAddress = new Uri(origin),
            Timeout = TimeSpan.FromSeconds(10),
        };
        try
        {
            // The API refuses a cookie-authenticated write whose Origin isn't the web UI's own.
            http.DefaultRequestHeaders.Add("Origin", origin);

            using HttpResponseMessage signIn = await SendAsync(
                http,
                HttpMethod.Post,
                SignInPath,
                new { username = "admin", password },
                cancellationToken
            );
            if (!signIn.Headers.TryGetValues("Set-Cookie", out IEnumerable<string>? cookies))
                throw new InvalidOperationException("The sign-in set no session cookie.");

            http.DefaultRequestHeaders.Add("Cookie", string.Join("; ", cookies.Select(static c => c.Split(';')[0])));
            return new ApiClient(http);
        }
        catch
        {
            http.Dispose();
            throw;
        }
    }

    public async Task<JsonDocument> GetJsonAsync(Uri path, CancellationToken cancellationToken)
    {
        using HttpResponseMessage response = await _http.GetAsync(path, cancellationToken);
        response.EnsureSuccessStatusCode();
        await using Stream body = await response.Content.ReadAsStreamAsync(cancellationToken);
        return await JsonDocument.ParseAsync(body, cancellationToken: cancellationToken);
    }

    /// <summary>Turns query history off, so a run measures the server without recording each query.</summary>
    public async Task TurnOffQueryHistoryAsync(CancellationToken cancellationToken)
    {
        // The PUT replaces the whole section, so the current settings go back with one field changed.
        using HttpResponseMessage current = await _http.GetAsync(LoggingPath, cancellationToken);
        current.EnsureSuccessStatusCode();
        JsonNode? settings = await current.Content.ReadFromJsonAsync<JsonNode>(cancellationToken);
        if (settings?["queryHistory"] is not JsonObject history)
            throw new InvalidOperationException($"GET {LoggingPath} returned no queryHistory section.");

        history["enabled"] = false;
        using HttpResponseMessage put = await SendAsync(_http, HttpMethod.Put, LoggingPath, settings, cancellationToken);
    }

    /// <summary>When the most recently downloaded block list was downloaded, or null when none has been.</summary>
    public async Task<DateTime?> ListsUpdatedAtAsync(CancellationToken cancellationToken)
    {
        using JsonDocument lists = await GetJsonAsync(ListsPath, cancellationToken);
        DateTime? newest = null;
        foreach (JsonElement list in lists.RootElement.GetProperty("items").EnumerateArray())
        {
            if (list.GetProperty("lastUpdatedAt") is { ValueKind: JsonValueKind.String } at
                && (at.GetDateTime() is DateTime updated)
                && ((newest is null) || (updated > newest)))
            {
                newest = updated;
            }
        }

        return newest;
    }

    /// <summary>Asks the server to download every enabled block list again. It answers at once and downloads after.
    /// </summary>
    public async Task UpdateListsAsync(CancellationToken cancellationToken)
    {
        using HttpResponseMessage response =
            await SendAsync(_http, HttpMethod.Post, UpdateListsPath, new { }, cancellationToken);
    }

    public void Dispose() => _http.Dispose();

    private static async Task<HttpResponseMessage> SendAsync(
        HttpClient http,
        HttpMethod method,
        Uri path,
        object body,
        CancellationToken cancellationToken
    )
    {
        using HttpRequestMessage request = new(method, path) { Content = JsonContent.Create(body) };
        HttpResponseMessage response = await http.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            int status = (int)response.StatusCode;
            string reply = await response.Content.ReadAsStringAsync(cancellationToken);
            response.Dispose();
            throw new InvalidOperationException($"{method} {path} was refused ({status}): {reply}");
        }

        return response;
    }
}
