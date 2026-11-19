#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using DnsServerCore.Auth;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Primitives;
using Microsoft.Win32.SafeHandles;

namespace DnsServerCore.Api;

/// <param name="Date">The day the file holds, <c>yyyy-MM-dd</c>, in the log's own time zone.</param>
internal sealed record ServerLogFileResponse(string Date, long SizeBytes);

/// <param name="At">Null for lines at the top of a file that no timestamp line leads.</param>
internal sealed record ServerLogLineResponse(DateTime? At, string Text);

internal sealed record ServerLogPageResponse(IReadOnlyList<ServerLogLineResponse> Items, string? NextCursor);

/// <summary>
/// The server's own log under /api/v1/logs, in the logs section: one file per day, named by its date. The lines carry
/// no level, so there is no level filter.
/// </summary>
internal sealed class ServerLogEndpoints
{
    private const string DateFormat = "yyyy-MM-dd";
    private const int DefaultLimit = 100;
    private const int MaxLimit = 1000;
    private const int MaxFilterChars = 200;

    private readonly IApiHost _host;

    private ServerLogEndpoints(IApiHost host)
    {
        _host = host;
    }

    public static void Map(RouteGroupBuilder api, IApiHost host)
    {
        ServerLogEndpoints endpoints = new(host);
        RouteGroupBuilder logs = api.MapGroup("/logs").RequireSection(PermissionSection.Logs);

        logs.MapGet("", endpoints.List);
        logs.MapGet("/{date}", endpoints.ReadAsync);
        logs.MapGet("/{date}/file", endpoints.Download);
        logs.MapDelete("/{date}", endpoints.Delete);
    }

    /// <summary>Every day's file, newest first.</summary>
    private IResult List()
    {
        List<ServerLogFileResponse> items = [];

        foreach (string path in _host.Log.ListLogFiles())
        {
            string name = Path.GetFileNameWithoutExtension(path);
            if (!IsDate(name))
                continue;

            FileInfo info = new(path);
            if (info.Exists)
                items.Add(new ServerLogFileResponse(name, info.Length));
        }

        items.Sort(static (x, y) => string.CompareOrdinal(y.Date, x.Date));
        return ApiJson.Ok(new ItemsResponse<ServerLogFileResponse>(items));
    }

    /// <summary>
    /// A page of a day's entries in file order. With no cursor it is the newest <c>limit</c>; each
    /// <c>nextCursor</c> pages back toward the start of the day. <c>q</c> keeps entries holding that text.
    /// </summary>
    private async Task<IResult> ReadAsync(HttpContext context, string date, CancellationToken cancellationToken)
    {
        IQueryCollection query = context.Request.Query;

        int limit = DefaultLimit;
        if (Single(query, "limit") is string limitText)
        {
            if (!int.TryParse(limitText, NumberStyles.None, CultureInfo.InvariantCulture, out limit)
                || (limit < 1) || (limit > MaxLimit))
            {
                return ApiProblem.BadRequest("limit must be a whole number from 1 to " + MaxLimit + ".");
            }
        }

        long before = long.MaxValue;
        if (Single(query, "cursor") is string cursor)
        {
            if (!ServerLogReader.TryDecodeCursor(cursor, out before))
                return ApiProblem.BadRequest("The cursor isn't one this endpoint gave out.");
        }

        string? filter = Single(query, "q");
        if (filter is not null)
        {
            filter = filter.Trim();
            if (filter.Length > MaxFilterChars)
                return ApiProblem.BadRequest("q is longer than " + MaxFilterChars + " characters.");
        }

        if (OpenDay(date) is not SafeFileHandle file)
            return ApiProblem.NotFound();

        ServerLogPage page;
        using (file)
        {
            page = await ServerLogReader.ReadPageAsync(
                file,
                before,
                limit,
                filter,
                ServerLogReader.DefaultScanBudget,
                cancellationToken
            );
        }

        List<ServerLogLineResponse> items = new(page.Items.Count);
        foreach (ServerLogEntry entry in page.Items)
            items.Add(new ServerLogLineResponse(entry.At, entry.Text));

        string? next = page.NextBefore is long offset ? ServerLogReader.EncodeCursor(offset) : null;
        return ApiJson.Ok(new ServerLogPageResponse(items, next));
    }

    /// <summary>The day's file as a text/plain download.</summary>
    private IResult Download(string date)
    {
        if (PathOf(date) is not string path)
            return ApiProblem.NotFound();

        FileStream stream;
        try
        {
            stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return ApiProblem.NotFound();
        }

        return TypedResults.File(stream, "text/plain; charset=utf-8", date + ".log");
    }

    private IResult Delete(HttpContext context, string date)
    {
        UserSession caller = ApiCaller.Require(context);

        if ((PathOf(date) is not string path) || !File.Exists(path))
            return ApiProblem.NotFound();

        _host.Log.DeleteLogFile(date);
        _host.Log.Write(
            _host.GetClientEndPoint(context),
            "[" + caller.User.Username + "] Log file was deleted: " + date
        );

        return TypedResults.NoContent();
    }

    /// <summary>The file for a day, or null when the date isn't one or no file has it.</summary>
    private SafeFileHandle? OpenDay(string date)
    {
        if (PathOf(date) is not string path)
            return null;

        try
        {
            return File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    /// <summary>The path a day's file has, or null when <paramref name="date"/> isn't a date.</summary>
    private string? PathOf(string date) =>
        IsDate(date) ? Path.Combine(_host.Log.LogFolderAbsolutePath, date + ".log") : null;

    private static bool IsDate(string name) =>
        DateTime.TryParseExact(name, DateFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out _);

    /// <summary>A query parameter given once, or null when absent. Given twice is a 400.</summary>
    private static string? Single(IQueryCollection query, string name)
    {
        if (!query.TryGetValue(name, out StringValues values) || (values.Count == 0))
            return null;

        if (values.Count > 1)
            throw new ApiProblemException(ApiProblem.BadRequest(name + " was given more than once."));

        return values[0];
    }
}
