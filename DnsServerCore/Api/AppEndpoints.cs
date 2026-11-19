#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using DnsServerCore.ApplicationCommon;
using DnsServerCore.Auth;
using DnsServerCore.Dns;
using DnsServerCore.Dns.Applications;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing;
using Microsoft.Net.Http.Headers;

namespace DnsServerCore.Api;

/// <param name="Class">The class path an APP record names.</param>
/// <param name="DataTemplate">The record data the class expects, as the app's own example.</param>
internal sealed record AppRecordClassResponse(string Class, string? Description, string? DataTemplate);

internal sealed record AppResponse(
    string Name,
    string Version,
    string? Description,
    IReadOnlyList<AppRecordClassResponse> RecordClasses
);

/// <summary>
/// DNS apps under /api/v1/apps, in the apps section. Installing and updating need apps: delete, as upstream's do,
/// since an app runs its own code inside the server.
/// </summary>
internal sealed class AppEndpoints
{
    /// <summary>The largest config an app takes, in bytes.</summary>
    public const int MaxConfigBytes = 1024 * 1024;

    private const int MaxAppMessageChars = 500;

    // The parse options the kept apps read their config with, plus trailing commas.
    private static readonly JsonDocumentOptions ConfigParseOptions = new()
    {
        AllowTrailingCommas = true,
        CommentHandling = JsonCommentHandling.Skip,
    };

    private static readonly UTF8Encoding StrictUtf8 = new(
        encoderShouldEmitUTF8Identifier: false,
        throwOnInvalidBytes: true
    );

    private readonly IApiHost _host;
    private readonly AppPackageLimits _limits;

    private AppEndpoints(IApiHost host, AppPackageLimits limits)
    {
        _host = host;
        _limits = limits;
    }

    public static void Map(RouteGroupBuilder api, IApiHost host)
    {
        AppEndpoints endpoints = new(host, AppPackageLimits.Default);
        RouteGroupBuilder apps = api.MapGroup("/apps").RequireSection(PermissionSection.Apps);

        apps.MapGet("", endpoints.List);
        apps.MapPost("", endpoints.InstallAsync).RequirePermission(PermissionSection.Apps, PermissionFlag.Delete);
        apps.MapPut("/{name}/package", endpoints.UpdateAsync)
            .RequirePermission(PermissionSection.Apps, PermissionFlag.Delete);
        apps.MapDelete("/{name}", endpoints.UninstallAsync);
        apps.MapGet("/{name}/config", endpoints.GetConfigAsync);
        apps.MapPut("/{name}/config", endpoints.SetConfigAsync);
    }

    private IResult List()
    {
        List<AppResponse> items = [.. _host.Apps.Applications.Values
            .OrderBy(static app => app.Name, StringComparer.OrdinalIgnoreCase)
            .Select(Describe)];

        return ApiJson.Ok(new ItemsResponse<AppResponse>(items));
    }

    /// <summary>Installs an app from a multipart upload holding <c>name</c> and the zip as <c>file</c>.</summary>
    private async Task<IResult> InstallAsync(HttpContext context, CancellationToken cancellationToken)
    {
        UserSession caller = ApiCaller.Require(context);
        IFormCollection form = await AppPackage.ReadFormAsync(context, _limits, cancellationToken);

        string name = form["name"].ToString().Trim();
        IFormFile? file = AppPackage.FileOf(form);
        Dictionary<string, string[]> errors = new(StringComparer.Ordinal);

        if (AppPackage.NameError(name) is string nameError)
            errors["name"] = [nameError];

        await using Stream? zip = await OpenZipAsync(file, errors, cancellationToken);

        if ((zip is null) || (errors.Count > 0))
            return ApiProblem.ValidationFailed(errors);

        DnsApplicationManager manager = _host.Apps;
        if (manager.Applications.ContainsKey(name))
            return ApiProblem.Conflict("An app with this name is installed.");

        DnsApplication application;
        try
        {
            application = await manager.InstallApplicationAsync(name, zip);
        }
        catch (InvalidDataException)
        {
            return FileProblem("The zip couldn't be unpacked.");
        }
        catch (DnsServerException) when (manager.Applications.ContainsKey(name))
        {
            return ApiProblem.Conflict("An app with this name is installed.");
        }

        if (application.DnsApplications.Count == 0)
        {
            await manager.UninstallApplicationAsync(name);
            return FileProblem("The zip holds no DNS app.");
        }

        _host.Log.Write(
            _host.GetClientEndPoint(context),
            "[" + caller.User.Username + "] DNS application '" + name + "' was installed."
        );

        return ApiJson.Created(Describe(application));
    }

    /// <summary>Replaces an installed app's files from a zip, keeping its config.</summary>
    private async Task<IResult> UpdateAsync(HttpContext context, string name, CancellationToken cancellationToken)
    {
        UserSession caller = ApiCaller.Require(context);
        DnsApplicationManager manager = _host.Apps;

        if (!manager.Applications.ContainsKey(name))
            return ApiProblem.NotFound();

        IFormCollection form = await AppPackage.ReadFormAsync(context, _limits, cancellationToken);
        Dictionary<string, string[]> errors = new(StringComparer.Ordinal);
        await using Stream? zip = await OpenZipAsync(AppPackage.FileOf(form), errors, cancellationToken);

        if (zip is null)
            return ApiProblem.ValidationFailed(errors);

        DnsApplication application;
        try
        {
            application = await manager.UpdateApplicationAsync(name, zip);
        }
        catch (InvalidDataException)
        {
            return FileProblem("The zip couldn't be unpacked.");
        }
        catch (DnsServerException) when (!manager.Applications.ContainsKey(name))
        {
            return ApiProblem.NotFound();
        }

        _host.Log.Write(
            _host.GetClientEndPoint(context),
            "[" + caller.User.Username + "] DNS application '" + name + "' was updated."
        );

        return ApiJson.Ok(Describe(application));
    }

    private async Task<IResult> UninstallAsync(HttpContext context, string name)
    {
        UserSession caller = ApiCaller.Require(context);
        DnsApplicationManager manager = _host.Apps;

        if (!manager.Applications.ContainsKey(name))
            return ApiProblem.NotFound();

        await manager.UninstallApplicationAsync(name);
        _host.Log.Write(
            _host.GetClientEndPoint(context),
            "[" + caller.User.Username + "] DNS application '" + name + "' was uninstalled."
        );

        return TypedResults.NoContent();
    }

    /// <summary>The config file verbatim, or an empty body when the app has none.</summary>
    private async Task<IResult> GetConfigAsync(string name)
    {
        if (!_host.Apps.Applications.TryGetValue(name, out DnsApplication? application))
            return ApiProblem.NotFound();

        string? config = await application.GetConfigAsync();
        return TypedResults.Text(config ?? "", "text/plain", Encoding.UTF8);
    }

    /// <summary>
    /// Saves a config the app accepts. Text that isn't JSON is refused before the app sees it; a config the app
    /// throws on is refused with the app's own message, and the app goes back to its saved config.
    /// </summary>
    private async Task<IResult> SetConfigAsync(HttpContext context, string name, CancellationToken cancellationToken)
    {
        UserSession caller = ApiCaller.Require(context);

        if (!_host.Apps.Applications.TryGetValue(name, out DnsApplication? application))
            return ApiProblem.NotFound();

        string text = await ReadTextAsync(context, cancellationToken);
        string? config = string.IsNullOrWhiteSpace(text) ? null : text;

        if (config is not null)
        {
            try
            {
                using JsonDocument parsed = JsonDocument.Parse(config, ConfigParseOptions);
            }
            catch (JsonException ex)
            {
                string where = (ex.LineNumber is long line) && (ex.BytePositionInLine is long position)
                    ? "Check line " + (line + 1) + ", position " + (position + 1) + "."
                    : "Check the JSON syntax.";

                return ConfigProblem(where, "The config isn't valid JSON.");
            }
        }

        IPEndPoint client = _host.GetClientEndPoint(context);
        try
        {
            await application.SetConfigAsync(config);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _host.Log.Write(client, "DNS application '" + name + "' refused a new config.", ex);

            // Apps already given the refused config read the saved one again.
            await application.InitializeAsync();

            return ConfigProblem(AppMessage(ex), "The app refused this config.");
        }

        _host.Log.Write(
            client,
            "[" + caller.User.Username + "] DNS application '" + name + "' config was saved."
        );

        return TypedResults.NoContent();
    }

    /// <summary>
    /// The upload's zip, checked, as a seekable stream; or null with the reason under <c>file</c> in
    /// <paramref name="errors"/>.
    /// </summary>
    private async Task<Stream?> OpenZipAsync(
        IFormFile? file,
        Dictionary<string, string[]> errors,
        CancellationToken cancellationToken
    )
    {
        if ((file is null) || (file.Length == 0))
        {
            errors["file"] = ["Choose the app's zip file."];
            return null;
        }

        if (file.Length > _limits.MaxBytes)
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

        if (AppPackage.Check(zip, _limits) is string problem)
        {
            await zip.DisposeAsync();
            errors["file"] = [problem];
            return null;
        }

        return zip;
    }

    /// <summary>Reads a text/plain UTF-8 body of at most <see cref="MaxConfigBytes"/>.</summary>
    private static async Task<string> ReadTextAsync(HttpContext context, CancellationToken cancellationToken)
    {
        HttpRequest request = context.Request;

        if (!MediaTypeHeaderValue.TryParse(request.ContentType, out MediaTypeHeaderValue? mediaType)
            || !mediaType.MediaType.Equals("text/plain", StringComparison.OrdinalIgnoreCase))
        {
            throw new ApiProblemException(ApiProblem.UnsupportedMediaType("Send the config as text/plain."));
        }

        if (request.ContentLength > MaxConfigBytes)
            throw new ApiProblemException(ApiProblem.TooLarge());

        IHttpMaxRequestBodySizeFeature? bodyLimit = context.Features.Get<IHttpMaxRequestBodySizeFeature>();
        if (bodyLimit is { IsReadOnly: false })
            bodyLimit.MaxRequestBodySize = MaxConfigBytes;

        using MemoryStream body = new();
        byte[] buffer = new byte[16 * 1024];
        int read;
        while ((read = await request.Body.ReadAsync(buffer, cancellationToken)) > 0)
        {
            if (body.Length + read > MaxConfigBytes)
                throw new ApiProblemException(ApiProblem.TooLarge());

            body.Write(buffer, 0, read);
        }

        ReadOnlySpan<byte> bytes = body.GetBuffer().AsSpan(0, (int)body.Length);
        if (bytes.StartsWith(Encoding.UTF8.Preamble))
            bytes = bytes[Encoding.UTF8.Preamble.Length..];

        try
        {
            return StrictUtf8.GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            throw new ApiProblemException(ApiProblem.BadRequest("The config isn't UTF-8 text."));
        }
    }

    private static ApiProblem FileProblem(string message) =>
        ApiProblem.ValidationFailed(new Dictionary<string, string[]>(StringComparer.Ordinal) { ["file"] = [message] });

    private static ApiProblem ConfigProblem(string message, string title) =>
        ApiProblem.ValidationFailed(
            new Dictionary<string, string[]>(StringComparer.Ordinal) { ["config"] = [message] },
            title
        );

    /// <summary>The message an app threw with, shortened, for the person editing its config.</summary>
    private static string AppMessage(Exception ex)
    {
        string message = ex.Message.Trim();

        if (message.Length == 0)
            return "The app couldn't use this config.";

        return message.Length <= MaxAppMessageChars ? message : message[..MaxAppMessageChars] + "…";
    }

    private static AppResponse Describe(DnsApplication application)
    {
        List<AppRecordClassResponse> classes = [];

        foreach (KeyValuePair<string, IDnsApplication> app in application.DnsApplications)
        {
            if (app.Value is IDnsAppRecordRequestHandler handler)
            {
                classes.Add(
                    new AppRecordClassResponse(app.Key, app.Value.Description, handler.ApplicationRecordDataTemplate)
                );
            }
        }

        classes.Sort(static (x, y) => string.CompareOrdinal(x.Class, y.Class));

        return new AppResponse(
            application.Name,
            DnsWebService.GetCleanVersion(application.Version),
            application.Description,
            classes
        );
    }
}
