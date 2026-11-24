#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using DnsServerCore.Auth;
using DnsServerCore.Data;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Primitives;

namespace DnsServerCore.Api;

/// <summary>The parts of the server a backup holds and a restore replaces.</summary>
[Flags]
internal enum BackupParts : byte
{
    None = 0,

    /// <summary>
    /// porter.db: settings, users and sessions, zones and their keys, DHCP, devices, blocking, and certificates.
    /// </summary>
    Porter = 1,

    /// <summary>history.db: statistics and the query log.</summary>
    History = 2,

    /// <summary>Installed DNS apps and their configs.</summary>
    Apps = 4,
}

internal sealed record BackupInspectResponse(IReadOnlyList<string> Parts);

internal sealed record BackupRestoreResponse(IReadOnlyList<string> Parts);

/// <summary>The parts' API names, and which files in a backup zip belong to each.</summary>
internal static class BackupZip
{
    private const string Field = "parts";
    private const string PartList = "Use porter, history, or apps.";

    private static readonly (string Name, BackupParts Part)[] Parts =
    [
        ("porter", BackupParts.Porter),
        ("history", BackupParts.History),
        ("apps", BackupParts.Apps),
    ];

    /// <summary>
    /// The section each part belongs to, and the flag it needs there on top of the settings: delete every backup
    /// call holds. porter.db holds password hashes, sessions, and keys, so it needs administration: delete to
    /// download as well as to restore. The others need view to download and delete to restore, since a restored app
    /// runs its own code.
    /// </summary>
    private static readonly PartOwner[] Owners =
    [
        new(BackupParts.Porter, PermissionSection.Administration, PermissionFlag.Delete, PermissionFlag.Delete),
        new(BackupParts.History, PermissionSection.Logs, PermissionFlag.View, PermissionFlag.Delete),
        new(BackupParts.Apps, PermissionSection.Apps, PermissionFlag.View, PermissionFlag.Delete),
    ];

    /// <summary>
    /// The first section and flag, in the API's part order, that the caller lacks for <paramref name="parts"/>, or
    /// null when they hold every one.
    /// </summary>
    public static (PermissionSection Section, PermissionFlag Flag)? FirstMissing(
        BackupParts parts,
        bool restoring,
        Func<PermissionSection, PermissionFlag, bool> holds
    )
    {
        foreach (PartOwner owner in Owners)
        {
            PermissionFlag flag = restoring ? owner.Restore : owner.Download;
            if (parts.HasFlag(owner.Part) && !holds(owner.Section, flag))
                return (owner.Section, flag);
        }

        return null;
    }

    private readonly record struct PartOwner(
        BackupParts Part,
        PermissionSection Section,
        PermissionFlag Download,
        PermissionFlag Restore
    );

    /// <summary>A comma-separated list of part names, with each bad name reported under <c>parts</c>.</summary>
    public static BackupParts Parse(string? text, Dictionary<string, string[]> errors)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            errors[Field] = ["Pick at least one part."];
            return BackupParts.None;
        }

        BackupParts parts = BackupParts.None;
        List<string> problems = [];

        foreach (string name in text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            BackupParts part = Array.Find(Parts, entry => entry.Name == name).Part;

            if (part != BackupParts.None)
                parts |= part;
            else
                problems.Add("'" + FieldErrors.Shorten(name) + "' isn't a part. " + PartList);
        }

        if (problems.Count > 0)
            errors[Field] = [.. problems];
        else if (parts == BackupParts.None)
            errors[Field] = ["Pick at least one part."];

        return parts;
    }

    /// <summary>The parts' names, in the order the API lists them.</summary>
    public static List<string> Names(BackupParts parts) =>
        [.. Parts.Where(entry => parts.HasFlag(entry.Part)).Select(static entry => entry.Name)];

    /// <summary>The parts a backup zip holds files for.</summary>
    public static BackupParts PartsIn(ZipArchive archive)
    {
        BackupParts parts = BackupParts.None;

        foreach (ZipArchiveEntry entry in archive.Entries)
        {
            if (entry.FullName == DataStore.FileName(DatabaseName.Porter))
                parts |= BackupParts.Porter;
            else if (entry.FullName == DataStore.FileName(DatabaseName.History))
                parts |= BackupParts.History;
            else if (IsAppFile(entry))
                parts |= BackupParts.Apps;
        }

        return parts;
    }

    /// <summary>Refuses a zip that holds no part, for <see cref="ZipUpload.OpenAsync"/>.</summary>
    public static string? HasParts(ZipArchive archive) =>
        PartsIn(archive) == BackupParts.None
            ? "The file isn't a Porter backup: it holds no porter.db, history.db, or apps."
            : null;

    private static bool IsAppFile(ZipArchiveEntry entry) =>
        entry.FullName.StartsWith(DatabaseBackup.AppsFolder + "/", StringComparison.Ordinal) && (entry.Name.Length > 0);
}

/// <summary>
/// /api/v1/backup: a zip of the parts picked, and a restore from one. Every call needs settings: delete, and each
/// part its own section's flag besides. A restore checks the file and stages it, and the whole service then restarts
/// onto it, so nothing is replaced while the server is using it. Restoring porter.db replaces every user and
/// session, which a token can't do, so it needs a console session.
/// </summary>
internal sealed class BackupEndpoints
{
    /// <summary>A backup holds whole databases, so it may be far larger than an app's zip.</summary>
    internal static ZipUploadLimits UploadLimits { get; } =
        new(1024L * 1024 * 1024, 8L * 1024 * 1024 * 1024, 10_000);

    private readonly IApiHost _host;
    private readonly SemaphoreSlim _restoring = new(1, 1);

    private BackupEndpoints(IApiHost host)
    {
        _host = host;
    }

    public static void Map(RouteGroupBuilder api, IApiHost host)
    {
        BackupEndpoints endpoints = new(host);
        RouteGroupBuilder backup = api.MapGroup("/backup")
            .RequirePermission(PermissionSection.Settings, PermissionFlag.Delete);

        backup.MapGet("", endpoints.DownloadAsync);
        backup.MapPost("/inspect", endpoints.InspectAsync);
        backup.MapPost("/restore", endpoints.RestoreAsync);
    }

    private async Task<IResult> DownloadAsync(HttpContext context, CancellationToken cancellationToken)
    {
        UserSession caller = ApiCaller.Require(context);
        Dictionary<string, string[]> errors = new(StringComparer.Ordinal);
        BackupParts parts = BackupZip.Parse(ApiQuery.Single(context.Request.Query, "parts"), errors);

        if (errors.Count > 0)
            return ApiProblem.ValidationFailed(errors);

        if (Refused(caller, parts, restoring: false) is ApiProblem refused)
            return refused;

        FileStream zip = new(
            Path.GetTempFileName(),
            FileMode.Create,
            FileAccess.ReadWrite,
            FileShare.None,
            81920,
            FileOptions.DeleteOnClose | FileOptions.Asynchronous
        );

        try
        {
            await _host.BackupAsync(zip, parts, cancellationToken);
        }
        catch
        {
            await zip.DisposeAsync();
            throw;
        }

        zip.Position = 0;
        _host.Log.Write(
            _host.GetClientEndPoint(context),
            "[" + caller.User.Username + "] A backup was downloaded: " + string.Join(", ", BackupZip.Names(parts))
            + "."
        );

        string name = _host.ServerDomain
            + DateTime.UtcNow.ToString("_yyyy-MM-dd_HH-mm-ss", CultureInfo.InvariantCulture) + "_backup.zip";
        return TypedResults.File(zip, "application/zip", name);
    }

    /// <summary>The parts an uploaded backup holds, so the console can offer them for a restore.</summary>
    private async Task<IResult> InspectAsync(HttpContext context, CancellationToken cancellationToken)
    {
        IFormCollection form = await ZipUpload.ReadFormAsync(context, UploadLimits, cancellationToken);
        Dictionary<string, string[]> errors = new(StringComparer.Ordinal);
        await using Stream? zip = await OpenAsync(form, errors, cancellationToken);

        if (zip is null)
            return ApiProblem.ValidationFailed(errors);

        using ZipArchive archive = new(zip, ZipArchiveMode.Read, leaveOpen: true, Encoding.UTF8);
        return ApiJson.Ok(new BackupInspectResponse(BackupZip.Names(BackupZip.PartsIn(archive))));
    }

    private async Task<IResult> RestoreAsync(HttpContext context, CancellationToken cancellationToken)
    {
        UserSession caller = ApiCaller.Require(context);
        IFormCollection form = await ZipUpload.ReadFormAsync(context, UploadLimits, cancellationToken);
        Dictionary<string, string[]> errors = new(StringComparer.Ordinal);

        StringValues named = form["parts"];
        if (named.Count > 1)
            return ApiProblem.BadRequest("parts was given more than once.");

        BackupParts parts = BackupZip.Parse(named.Count == 0 ? null : named[0], errors);
        if (Refused(caller, parts, restoring: true) is ApiProblem refused)
            return refused;

        await using Stream? zip = await OpenAsync(form, errors, cancellationToken);
        if ((zip is null) || (errors.Count > 0))
            return ApiProblem.ValidationFailed(errors);

        using (ZipArchive archive = new(zip, ZipArchiveMode.Read, leaveOpen: true, Encoding.UTF8))
        {
            BackupParts missing = parts & ~BackupZip.PartsIn(archive);
            if (missing != BackupParts.None)
            {
                errors["parts"] = ["The file holds no " + string.Join(", ", BackupZip.Names(missing)) + "."];
                return ApiProblem.ValidationFailed(errors);
            }
        }

        zip.Position = 0;
        if (!await _restoring.WaitAsync(0, cancellationToken))
            return ApiProblem.Conflict("Another restore is running.");

        try
        {
            await _host.StageRestoreAsync(zip, parts, cancellationToken);
        }
        catch (InvalidDataException ex)
        {
            _host.Log.Write(_host.GetClientEndPoint(context), "A backup was refused, and nothing changed.", ex);
            errors["file"] = [ex.Message];
            return ApiProblem.ValidationFailed(errors);
        }
        finally
        {
            _restoring.Release();
        }

        List<string> names = BackupZip.Names(parts);
        string restored = string.Join(", ", names);
        _host.Log.Write(
            _host.GetClientEndPoint(context),
            "[" + caller.User.Username + "] A backup was staged to restore: " + restored + "."
        );
        _host.Events.PublishNotice(
            PermissionSection.Settings,
            new NoticeEvent(
                NoticeLevel.Warning,
                "Porter is restarting onto a restored backup: " + restored + ".",
                "/console/settings/backup"
            )
        );

        _host.RestartSoon();
        return ApiJson.Ok(new BackupRestoreResponse(names));
    }

    private static Task<Stream?> OpenAsync(
        IFormCollection form,
        Dictionary<string, string[]> errors,
        CancellationToken cancellationToken
    ) =>
        ZipUpload.OpenAsync(
            ZipUpload.FileOf(form),
            UploadLimits,
            BackupZip.HasParts,
            "Choose a backup file.",
            errors,
            cancellationToken
        );

    /// <summary>
    /// Refuses a part whose own section the caller lacks the flag for, naming the first, and a restore of porter.db
    /// by a token.
    /// </summary>
    private ApiProblem? Refused(UserSession caller, BackupParts parts, bool restoring)
    {
        AuthManager authManager = _host.AuthManager;
        if (BackupZip.FirstMissing(parts, restoring, (section, flag) => authManager.IsPermitted(section, caller, flag))
            is (PermissionSection section, PermissionFlag flag))
        {
            return ApiProblem.Forbidden(section, flag);
        }

        return restoring && parts.HasFlag(BackupParts.Porter) && (caller.Type != UserSessionType.Console)
            ? ApiProblem.SessionRequired()
            : null;
    }
}
