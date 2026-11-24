#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Net.Http.Headers;

namespace DnsServerCore.Api;

/// <summary>How large an uploaded zip may be, packed and unpacked, and how many entries it may hold.</summary>
internal sealed record ZipUploadLimits(long MaxBytes, long MaxUnpackedBytes, int MaxEntries)
{
    public static ZipUploadLimits Default { get; } = new(64L * 1024 * 1024, 512L * 1024 * 1024, 10_000);
}

/// <summary>
/// What an upload must hold besides passing the size and path checks: why the zip can't be used, or null when it can.
/// </summary>
internal delegate string? ZipContentsCheck(ZipArchive archive);

/// <summary>
/// Reads a zip from a multipart upload and checks it before anything unpacks it. App packages and backups both come
/// in this way.
/// </summary>
internal static class ZipUpload
{
    // Room for the multipart boundaries, part headers, and the small fields around the zip itself.
    private const long FormOverheadBytes = 64 * 1024;

    /// <summary>
    /// Reads a multipart/form-data body no larger than the zip limit allows. Ends the request with 415 for another
    /// media type, 413 when the body is too large, and 400 when it can't be parsed.
    /// </summary>
    public static async Task<IFormCollection> ReadFormAsync(
        HttpContext context,
        ZipUploadLimits limits,
        CancellationToken cancellationToken
    )
    {
        HttpRequest request = context.Request;

        if (!MediaTypeHeaderValue.TryParse(request.ContentType, out MediaTypeHeaderValue? mediaType)
            || !mediaType.MediaType.Equals("multipart/form-data", StringComparison.OrdinalIgnoreCase))
        {
            throw new ApiProblemException(ApiProblem.UnsupportedMediaType("Send the zip as multipart/form-data."));
        }

        long maxBody = limits.MaxBytes + FormOverheadBytes;
        if (request.ContentLength > maxBody)
            throw new ApiProblemException(ApiProblem.TooLarge());

        // Kestrel then refuses a longer body, chunked or not, with a 413 the error filter maps.
        IHttpMaxRequestBodySizeFeature? bodyLimit = context.Features.Get<IHttpMaxRequestBodySizeFeature>();
        if (bodyLimit is { IsReadOnly: false })
            bodyLimit.MaxRequestBodySize = maxBody;

        try
        {
            // The form reader has a limit of its own, 128 MiB unless told otherwise, which a backup can pass.
            FormOptions options = new() { MultipartBodyLengthLimit = maxBody };
            return await request.ReadFormAsync(options, cancellationToken);
        }
        catch (InvalidDataException)
        {
            throw new ApiProblemException(ApiProblem.BadRequest("The upload couldn't be read."));
        }
    }

    /// <summary>The upload's <c>file</c> part, or null when there is none.</summary>
    public static IFormFile? FileOf(IFormCollection form) => form.Files.GetFile("file");

    /// <summary>
    /// The upload's zip, checked, as a seekable stream; or null with the reason under <c>file</c> in
    /// <paramref name="errors"/>. A file over the limit ends the request with 413.
    /// </summary>
    /// <param name="missing">The message when no file, or an empty one, was sent.</param>
    public static async Task<Stream?> OpenAsync(
        IFormFile? file,
        ZipUploadLimits limits,
        ZipContentsCheck contents,
        string missing,
        Dictionary<string, string[]> errors,
        CancellationToken cancellationToken
    )
    {
        if ((file is null) || (file.Length == 0))
        {
            errors["file"] = [missing];
            return null;
        }

        if (file.Length > limits.MaxBytes)
            throw new ApiProblemException(ApiProblem.TooLarge());

        Stream zip = file.OpenReadStream();
        if (!zip.CanSeek)
        {
            MemoryStream copy = new((int)file.Length);
            await zip.CopyToAsync(copy, cancellationToken);
            await zip.DisposeAsync();
            copy.Position = 0;
            zip = copy;
        }

        if (Check(zip, limits, contents) is string problem)
        {
            await zip.DisposeAsync();
            errors["file"] = [problem];
            return null;
        }

        return zip;
    }

    /// <summary>
    /// Why the zip can't be used, or null when it can. Rejects a file that isn't a zip, one with too many entries or
    /// too many bytes unpacked, and an entry whose path would land outside the folder it unpacks into, then asks
    /// <paramref name="contents"/>.
    /// </summary>
    public static string? Check(Stream zip, ZipUploadLimits limits, ZipContentsCheck contents)
    {
        long start = zip.Position;
        try
        {
            using ZipArchive archive = new(zip, ZipArchiveMode.Read, leaveOpen: true, Encoding.UTF8);

            if (archive.Entries.Count > limits.MaxEntries)
                return "The zip holds more than " + limits.MaxEntries + " files.";

            long unpacked = 0;
            foreach (ZipArchiveEntry entry in archive.Entries)
            {
                if (!IsInsideFolder(entry.FullName))
                    return "The zip holds a path outside the folder it unpacks into: " + entry.FullName;

                // The declared size is safe to trust: .NET's reader stops an entry there, however far it inflates.
                unpacked += entry.Length;
                if (unpacked > limits.MaxUnpackedBytes)
                    return "The zip unpacks to more than " + (limits.MaxUnpackedBytes / (1024 * 1024)) + " MiB.";
            }

            return contents(archive);
        }
        // A stream shorter than a zip's end record fails its seek rather than its format check.
        catch (Exception ex) when (ex is InvalidDataException or IOException or ArgumentOutOfRangeException)
        {
            return "The file isn't a zip.";
        }
        finally
        {
            zip.Position = start;
        }
    }

    /// <summary>
    /// Whether an entry's path stays inside the folder it is unpacked into: relative, with no <c>..</c> segment
    /// under either separator, no drive, and no NUL.
    /// </summary>
    public static bool IsInsideFolder(string entryPath)
    {
        if ((entryPath.Length == 0) || entryPath.Contains('\0'))
            return false;

        string path = entryPath.Replace('\\', '/');

        if (path.StartsWith('/') || ((path.Length >= 2) && (path[1] == ':')))
            return false;

        foreach (string segment in path.Split('/'))
        {
            if (segment == "..")
                return false;
        }

        return true;
    }
}
