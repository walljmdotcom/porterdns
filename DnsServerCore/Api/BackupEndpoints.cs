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

    /// <summary>dns.config, webservice.config, log.config, and certificate files in the config folder.</summary>
    Settings = 1,

    Zones = 2,

    /// <summary>DHCP scopes, with their leases and reservations.</summary>
    Dhcp = 4,

    /// <summary>Installed DNS apps and their configs.</summary>
    Apps = 8,

    /// <summary>auth.config and signin.config: users, groups, grants, sessions, tokens, and sign-in settings.</summary>
    SignIn = 16,
}

internal sealed record BackupInspectResponse(IReadOnlyList<string> Parts);

/// <param name="Restarting">Whether the DNS service or the web console restarts after the response.</param>
internal sealed record BackupRestoreResponse(IReadOnlyList<string> Parts, bool Restarting);

/// <summary>The parts' API names, and which files in a backup zip belong to each.</summary>
internal static class BackupZip
{
    private const string Field = "parts";
    private const string PartList = "Use settings, zones, dhcp, apps, or signIn.";

    private static readonly (string Name, BackupParts Part)[] Parts =
    [
        ("settings", BackupParts.Settings),
        ("zones", BackupParts.Zones),
        ("dhcp", BackupParts.Dhcp),
        ("apps", BackupParts.Apps),
        ("signIn", BackupParts.SignIn),
    ];

    /// <summary>
    /// The section each part belongs to, and the flag it needs there: to download it, since the zip carries that
    /// section's data, and to restore it, since a restore replaces what that section owns. Settings needs no more
    /// than the settings: delete every backup call holds.
    /// </summary>
    private static readonly PartOwner[] Owners =
    [
        new(BackupParts.Settings, PermissionSection.Settings, PermissionFlag.Delete, PermissionFlag.Delete),
        new(BackupParts.Zones, PermissionSection.Zones, PermissionFlag.View, PermissionFlag.Delete),
        new(BackupParts.Dhcp, PermissionSection.DhcpServer, PermissionFlag.View, PermissionFlag.Delete),
        new(BackupParts.Apps, PermissionSection.Apps, PermissionFlag.View, PermissionFlag.Delete),
        new(BackupParts.SignIn, PermissionSection.Administration, PermissionFlag.Delete, PermissionFlag.Delete),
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

    /// <summary>Parts the API names that a later phase adds.</summary>
    private static readonly string[] LaterParts = ["blocking", "stats", "queryHistory"];

    /// <summary>The config files each part restores, and the two bytes the engine's format starts with.</summary>
    private static readonly (string Entry, BackupParts Part, string Format)[] ConfigFiles =
    [
        ("dns.config", BackupParts.Settings, "DC"),
        ("webservice.config", BackupParts.Settings, "WC"),
        ("log.config", BackupParts.Settings, "LS"),
        ("auth.config", BackupParts.SignIn, "AS"),
        ("signin.config", BackupParts.SignIn, "SI"),
    ];

    /// <summary>The folders each part restores.</summary>
    private static readonly (string Prefix, BackupParts Part)[] Folders =
    [
        ("zones/", BackupParts.Zones),
        ("scopes/", BackupParts.Dhcp),
        ("apps/", BackupParts.Apps),
    ];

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
            else if (LaterParts.Contains(name, StringComparer.Ordinal))
                problems.Add("'" + name + "' isn't in backups yet.");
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
            foreach ((string name, BackupParts part, string _) in ConfigFiles)
            {
                if (entry.FullName == name)
                    parts |= part;
            }

            foreach ((string prefix, BackupParts part) in Folders)
            {
                if (entry.FullName.StartsWith(prefix, StringComparison.Ordinal) && (entry.Name.Length > 0))
                    parts |= part;
            }
        }

        return parts;
    }

    /// <summary>Refuses a zip that holds no part, for <see cref="ZipUpload.OpenAsync"/>.</summary>
    public static string? HasParts(ZipArchive archive) =>
        PartsIn(archive) == BackupParts.None
            ? "The file isn't a Porter backup: it holds no settings, zones, DHCP scopes, apps, or sign-in."
            : null;

    /// <summary>
    /// Why a part of <paramref name="parts"/> can't be restored from the zip: a config file or scope that isn't in
    /// the engine's format. Null when each one starts as it should.
    /// </summary>
    public static string? FormatProblem(ZipArchive archive, BackupParts parts)
    {
        foreach (ZipArchiveEntry entry in archive.Entries)
        {
            string? format = null;

            foreach ((string name, BackupParts part, string expected) in ConfigFiles)
            {
                if ((entry.FullName == name) && parts.HasFlag(part))
                    format = expected;
            }

            if (parts.HasFlag(BackupParts.Dhcp) && entry.FullName.StartsWith("scopes/", StringComparison.Ordinal)
                && entry.FullName.EndsWith(".scope", StringComparison.Ordinal))
            {
                format = "SC";
            }

            if ((format is not null) && !StartsWith(entry, format))
                return "The backup's " + FieldErrors.Shorten(entry.FullName) + " isn't a file Porter wrote.";
        }

        return null;
    }

    private static bool StartsWith(ZipArchiveEntry entry, string format)
    {
        Span<byte> start = stackalloc byte[2];

        try
        {
            using Stream stream = entry.Open();
            return (stream.ReadAtLeast(start, start.Length, throwOnEndOfStream: false) == start.Length)
                && start.SequenceEqual(Encoding.ASCII.GetBytes(format));
        }
        catch (InvalidDataException)
        {
            return false;
        }
    }
}

/// <summary>
/// /api/v1/backup: a zip of the parts picked, and a restore from one. Every call needs settings: delete, since a
/// backup holds secrets. Each part also needs its own section's flag: view to download zones, DHCP, or apps, and
/// delete to restore them, since a restored app runs its own code; sign-in needs administration: delete for both. A
/// restore replaces each part it is given, and restoring sign-in needs a console session, which the restored users
/// keep.
/// </summary>
internal sealed class BackupEndpoints
{
    private readonly IApiHost _host;
    private readonly ZipUploadLimits _limits;
    private readonly SemaphoreSlim _restoring = new(1, 1);

    private BackupEndpoints(IApiHost host, ZipUploadLimits limits)
    {
        _host = host;
        _limits = limits;
    }

    public static void Map(RouteGroupBuilder api, IApiHost host)
    {
        BackupEndpoints endpoints = new(host, ZipUploadLimits.Default);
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
            // The engine's backup can't be stopped part way, so a client that left is noticed once it ends.
            await _host.BackupAsync(zip, parts);
            cancellationToken.ThrowIfCancellationRequested();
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
        IFormCollection form = await ZipUpload.ReadFormAsync(context, _limits, cancellationToken);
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
        IFormCollection form = await ZipUpload.ReadFormAsync(context, _limits, cancellationToken);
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
                errors["parts"] = ["The file holds no " + string.Join(", ", BackupZip.Names(missing)) + "."];
            else if (BackupZip.FormatProblem(archive, parts) is string problem)
                errors["file"] = [problem];
        }

        if (errors.Count > 0)
            return ApiProblem.ValidationFailed(errors);

        zip.Position = 0;
        if (!await _restoring.WaitAsync(0, cancellationToken))
            return ApiProblem.Conflict("Another restore is running.");

        bool restarting;
        try
        {
            restarting = await _host.RestoreAsync(zip, parts, parts.HasFlag(BackupParts.SignIn) ? caller : null);
        }
        catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException)
        {
            _host.Log.Write(_host.GetClientEndPoint(context), "A backup couldn't be restored.", ex);
            errors["file"] =
                ["Part of the backup couldn't be read, after the parts before it were restored. See the server log."];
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
            "[" + caller.User.Username + "] A backup was restored: " + restored + "."
        );
        _host.Events.PublishNotice(
            PermissionSection.Settings,
            new NoticeEvent(NoticeLevel.Info, "A backup was restored: " + restored + ".", "/console/settings/backup")
        );

        return ApiJson.Ok(new BackupRestoreResponse(names, restarting));
    }

    private Task<Stream?> OpenAsync(
        IFormCollection form,
        Dictionary<string, string[]> errors,
        CancellationToken cancellationToken
    ) =>
        ZipUpload.OpenAsync(
            ZipUpload.FileOf(form),
            _limits,
            BackupZip.HasParts,
            "Choose a backup file.",
            errors,
            cancellationToken
        );

    /// <summary>
    /// Refuses a part whose own section the caller lacks the flag for, naming the first. Restoring sign-in changes
    /// who has access, which a token can't, and keeps the caller's own session, so it needs a console session too.
    /// </summary>
    private ApiProblem? Refused(UserSession caller, BackupParts parts, bool restoring)
    {
        AuthManager authManager = _host.AuthManager;
        if (BackupZip.FirstMissing(parts, restoring, (section, flag) => authManager.IsPermitted(section, caller, flag))
            is (PermissionSection section, PermissionFlag flag))
        {
            return ApiProblem.Forbidden(section, flag);
        }

        return restoring && parts.HasFlag(BackupParts.SignIn) && (caller.Type != UserSessionType.Console)
            ? ApiProblem.SessionRequired()
            : null;
    }
}
