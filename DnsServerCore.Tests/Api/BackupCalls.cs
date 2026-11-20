using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using DnsServerCore.Tests.Auth;
using Xunit;

namespace DnsServerCore.Tests.Api;

/// <summary>A backup download: the status, its headers, and the zip, or the problem body as bytes.</summary>
internal sealed record BackupDownload(HttpStatusCode Status, string? ContentType, string? FileName, byte[] Body)
{
    public string[] Entries => Zips.EntriesOf(Body);
}

/// <summary>Downloads and restores backups through /api/v1/backup, as a console session or a token.</summary>
internal static class BackupCalls
{
    /// <summary>Downloads a backup as the session, the admin's by default, or as <paramref name="token"/>.</summary>
    public static async Task<BackupDownload> DownloadAsync(
        WebServiceHarness web,
        string parts,
        string? session = null,
        string? token = null
    )
    {
        using HttpClient http = new() { BaseAddress = web.BaseAddress };
        using HttpRequestMessage request = new(HttpMethod.Get, "api/v1/backup?parts=" + Uri.EscapeDataString(parts));
        if (token is not null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        else
            request.Headers.Add("Cookie", Cookie(session ?? await web.AdminSessionAsync()));

        using HttpResponseMessage response = await http.SendAsync(request, TestContext.Current.CancellationToken);
        return new BackupDownload(
            response.StatusCode,
            response.Content.Headers.ContentType?.MediaType,
            response.Content.Headers.ContentDisposition?.FileName,
            await response.Content.ReadAsByteArrayAsync(TestContext.Current.CancellationToken)
        );
    }

    /// <summary>The admin's backup of <paramref name="parts"/>, which must succeed.</summary>
    public static async Task<byte[]> TakeAsync(WebServiceHarness web, string parts)
    {
        BackupDownload download = await DownloadAsync(web, parts);
        Assert.True(
            download.Status == HttpStatusCode.OK,
            download.Status + " " + Encoding.UTF8.GetString(download.Body)
        );
        return download.Body;
    }

    public static string Cookie(string session) => WebServiceHarness.ConsoleCookie + "=" + session;

    public static MultipartFormDataContent Upload(byte[] zip, string? parts) =>
        Upload(new ByteArrayContent(zip), parts);

    public static MultipartFormDataContent Upload(HttpContent file, string? parts)
    {
        MultipartFormDataContent body = new() { { file, "file", "backup.zip" } };
        if (parts is not null)
            body.Add(new StringContent(parts), "parts");

        return body;
    }

    /// <summary>Restores as a console session, the admin's unless another is given.</summary>
    public static async Task<V1Reply> RestoreAsync(
        WebServiceHarness web,
        byte[] zip,
        string parts,
        string? session = null
    ) =>
        await web.V1Async(
            HttpMethod.Post,
            "backup/restore",
            Upload(zip, parts),
            session ?? await web.AdminSessionAsync()
        );

    /// <summary>The messages a 422 lists under a field.</summary>
    public static string[] FieldErrors(V1Reply reply, string field)
    {
        reply.Expect(HttpStatusCode.UnprocessableEntity, "validation-failed");
        Assert.True(reply.Json.GetProperty("errors").TryGetProperty(field, out JsonElement messages), reply.ToString());
        return [.. messages.EnumerateArray().Select(static message => message.GetString() ?? "")];
    }
}
