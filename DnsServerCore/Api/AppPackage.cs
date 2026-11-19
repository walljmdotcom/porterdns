#nullable enable

using System;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Net.Http.Headers;

namespace DnsServerCore.Api;

/// <summary>How large an uploaded app zip may be, packed and unpacked, and how many entries it may hold.</summary>
internal sealed record AppPackageLimits(long MaxBytes, long MaxUnpackedBytes, int MaxEntries)
{
    public static AppPackageLimits Default { get; } = new(64L * 1024 * 1024, 512L * 1024 * 1024, 10_000);
}

/// <summary>Reads an app zip from a multipart upload and checks it before the engine unpacks it.</summary>
internal static class AppPackage
{
    // Room for the multipart boundaries, part headers, and the name field around the zip itself.
    private const long FormOverheadBytes = 64 * 1024;

    private static readonly char[] InvalidNameChars = Path.GetInvalidFileNameChars();

    /// <summary>
    /// Reads a multipart/form-data body no larger than the zip limit allows. Ends the request with 415 for another
    /// media type, 413 when the body is too large, and 400 when it can't be parsed.
    /// </summary>
    public static async Task<IFormCollection> ReadFormAsync(
        HttpContext context,
        AppPackageLimits limits,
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
            return await request.ReadFormAsync(cancellationToken);
        }
        catch (InvalidDataException)
        {
            throw new ApiProblemException(ApiProblem.BadRequest("The upload couldn't be read."));
        }
    }

    /// <summary>The upload's <c>file</c> part, or null when there is none.</summary>
    public static IFormFile? FileOf(IFormCollection form) => form.Files.GetFile("file");

    /// <summary>
    /// Why the zip can't be installed, or null when it can. Rejects a file that isn't a zip, one with too many
    /// entries or too many bytes unpacked, an entry whose path would land outside the app's folder, and a zip with no
    /// assembly to load.
    /// </summary>
    public static string? Check(Stream zip, AppPackageLimits limits)
    {
        long start = zip.Position;
        try
        {
            using ZipArchive archive = new(zip, ZipArchiveMode.Read, leaveOpen: true, Encoding.UTF8);

            if (archive.Entries.Count > limits.MaxEntries)
                return "The zip holds more than " + limits.MaxEntries + " files.";

            long unpacked = 0;
            bool hasAssembly = false;

            foreach (ZipArchiveEntry entry in archive.Entries)
            {
                if (!IsInsideFolder(entry.FullName))
                    return "The zip holds a path outside the app's folder: " + entry.FullName;

                // The declared size is safe to trust: .NET's reader stops an entry there, however far it inflates.
                unpacked += entry.Length;
                if (unpacked > limits.MaxUnpackedBytes)
                    return "The zip unpacks to more than " + (limits.MaxUnpackedBytes / (1024 * 1024)) + " MiB.";

                if (entry.FullName.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                    hasAssembly = true;
            }

            return hasAssembly ? null : "The zip holds no app assembly (.dll).";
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

    /// <summary>Why an app name can't be a folder name, or null when it can.</summary>
    public static string? NameError(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return "Enter a name.";

        if (name.Length > 100)
            return "Use at most 100 characters.";

        if ((name == ".") || (name == ".."))
            return "Choose another name.";

        foreach (char c in name)
        {
            if (char.IsControl(c) || (c is '/' or '\\' or ':') || (Array.IndexOf(InvalidNameChars, c) >= 0))
                return "A name can't hold /, \\, :, or control characters.";
        }

        return null;
    }
}
