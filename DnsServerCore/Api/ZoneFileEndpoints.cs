#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using DnsServerCore.Auth;
using DnsServerCore.Dns;
using DnsServerCore.Dns.ZoneManagers;
using DnsServerCore.Dns.Zones;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing;
using TechnitiumLibrary.Net.Dns.ResourceRecords;

namespace DnsServerCore.Api;

/// <param name="Imported">How many records the file held, glue and DNSSEC records left out.</param>
internal sealed record ZoneImportResponse(int Imported);

/// <summary>
/// A zone's records as RFC 1035 zone file text: export, replace, and import. Each record's comment follows it
/// after "; ", and a disabled record's comment is a JSON object, so a file exported here imports unchanged.
/// </summary>
internal sealed class ZoneFileEndpoints
{
    public const int MaxZoneFileBytes = 16 * 1024 * 1024;

    public const string RefusedMessage = "The zone refused a record in the file, so nothing changed.";

    private const string ZoneFileMediaType = "text/dns";

    private static readonly string[] TextMediaTypes = [ZoneFileMediaType, "text/plain"];

    private readonly IApiHost _host;

    private ZoneFileEndpoints(IApiHost host)
    {
        _host = host;
    }

    private AuthZoneManager Zones => _host.DnsServer.AuthZoneManager;

    public static void Map(RouteGroupBuilder zones, IApiHost host)
    {
        ZoneFileEndpoints endpoints = new(host);
        zones.MapGet("/{name}/file", endpoints.ExportAsync);
        zones.MapPut("/{name}/file", endpoints.ReplaceAsync);
        zones.MapPost("/{name}/import", endpoints.ImportAsync);
    }

    private async Task<IResult> ExportAsync(HttpContext context, string name)
    {
        AuthZoneInfo zone = ZoneAccess.Require(_host, context, name, PermissionFlag.View);

        using StringWriter text = new(CultureInfo.InvariantCulture);
        await ZoneFileRecords.WriteAsync(Zones, zone.Name, text);

        context.Response.Headers.ContentDisposition = "attachment; filename=\"" + zone.Name + ".zone\"";
        return TypedResults.Text(text.ToString(), ZoneFileMediaType, Encoding.UTF8);
    }

    /// <summary>Replaces every record with the file's, keeping the zone's serial counting up.</summary>
    private async Task<IResult> ReplaceAsync(HttpContext context, string name, CancellationToken cancellationToken)
    {
        AuthZoneInfo zone = ZoneAccess.Require(_host, context, name, PermissionFlag.Modify);
        string text = await ApiText.ReadBodyAsync(
            context,
            TextMediaTypes,
            MaxZoneFileBytes,
            "Send the zone file as text/dns or text/plain.",
            "The zone file",
            cancellationToken
        );

        return await ApplyAsync(context, zone, text, "file", true, true);
    }

    /// <summary>
    /// Adds a zone file's records, as a text/dns or text/plain body or a multipart upload's <c>file</c>. With
    /// <c>overwrite=true</c> each record set in the file replaces the zone's set of that name and type.
    /// </summary>
    private async Task<IResult> ImportAsync(HttpContext context, string name, CancellationToken cancellationToken)
    {
        AuthZoneInfo zone = ZoneAccess.Require(_host, context, name, PermissionFlag.Modify);

        bool overwrite = ApiQuery.Single(context.Request.Query, "overwrite") switch
        {
            null or "false" => false,
            "true" => true,
            _ => throw new ApiProblemException(ApiProblem.BadRequest("overwrite must be true or false.")),
        };

        string text = await ReadUploadAsync(context, cancellationToken);
        return await ApplyAsync(context, zone, text, "file", overwrite, false);
    }

    /// <summary>Reads the zone file and imports its records, putting the zone back when it refuses one.</summary>
    private async Task<IResult> ApplyAsync(
        HttpContext context,
        AuthZoneInfo zone,
        string text,
        string field,
        bool overwriteRecords,
        bool overwriteZone
    )
    {
        if (zone.Type is not (AuthZoneType.Primary or AuthZoneType.Forwarder))
            return ApiProblem.Conflict("Only primary and forwarder zones take records from a zone file.");

        List<DnsResourceRecord> records = await ReadZoneFileAsync(Zones, zone.Name, text, field);

        try
        {
            Zones.ImportRecordsOrRestore(zone.Name, records, overwriteRecords, overwriteZone);
        }
        catch (Exception ex) when (ex is DnsServerException or InvalidOperationException or ArgumentException)
        {
            _host.Log.Write(
                _host.GetClientEndPoint(context),
                "Zone '" + zone.DisplayName + "' refused a zone file.",
                ex
            );
            throw new ApiProblemException(FieldProblem(field, RefusedMessage));
        }

        await Zones.SaveZoneAsync(zone.Name);
        _host.Log.Write(
            _host.GetClientEndPoint(context),
            "[" + ApiCaller.Require(context).User.Username + "] " + records.Count + " record(s) were "
            + (overwriteZone ? "written over" : "imported into") + " " + zone.TypeName + " zone: " + zone.DisplayName
        );

        return ApiJson.Ok(new ZoneImportResponse(records.Count));
    }

    /// <summary>
    /// The records of zone file text for a zone, or a 422 under <paramref name="field"/> naming the line or record
    /// that can't be imported.
    /// </summary>
    internal static async Task<List<DnsResourceRecord>> ReadZoneFileAsync(
        AuthZoneManager zones,
        string zoneName,
        string text,
        string field
    )
    {
        try
        {
            return await ZoneFileRecords.ReadAsync(zones, zoneName, new StringReader(text));
        }
        catch (ZoneFileRecordException ex)
        {
            string message = ex.Problem == ZoneFileRecordProblem.OutsideZone
                ? "'" + FieldErrors.Shorten(ex.RecordName) + "' is outside the zone."
                : "'" + FieldErrors.Shorten(ex.RecordName) + "' isn't class IN. Only IN records can be imported.";

            throw new ApiProblemException(FieldProblem(field, message));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            string message = LineOf(ex.Message) is int line
                ? ex is NotSupportedException
                    ? "Line " + line + " uses $INCLUDE, which isn't supported."
                    : "Line " + line + " couldn't be read."
                : "The zone file couldn't be read.";

            throw new ApiProblemException(FieldProblem(field, message));
        }
    }

    /// <summary>The line number the zone file parser names at the end of its message, as in "on line # 12.".</summary>
    private static int? LineOf(string message)
    {
        const string Marker = "line # ";
        int at = message.LastIndexOf(Marker, StringComparison.Ordinal);
        if (at < 0)
            return null;

        ReadOnlySpan<char> rest = message.AsSpan(at + Marker.Length);
        int digits = 0;
        while ((digits < rest.Length) && char.IsAsciiDigit(rest[digits]))
            digits++;

        return int.TryParse(rest[..digits], NumberStyles.None, CultureInfo.InvariantCulture, out int line)
            ? line
            : null;
    }

    /// <summary>The zone file from a text/dns or text/plain body, or a multipart upload's <c>file</c>.</summary>
    private static async Task<string> ReadUploadAsync(HttpContext context, CancellationToken cancellationToken)
    {
        HttpRequest request = context.Request;

        if (!ApiText.HasMediaType(request, ["multipart/form-data"]))
        {
            return await ApiText.ReadBodyAsync(
                context,
                TextMediaTypes,
                MaxZoneFileBytes,
                "Send the zone file as text/dns or text/plain, or upload it as multipart/form-data.",
                "The zone file",
                cancellationToken
            );
        }

        // Room for the multipart boundaries and part headers around the file.
        const int formOverheadBytes = 64 * 1024;
        if (request.ContentLength > MaxZoneFileBytes + formOverheadBytes)
            throw new ApiProblemException(ApiProblem.TooLarge());

        IHttpMaxRequestBodySizeFeature? bodyLimit = context.Features.Get<IHttpMaxRequestBodySizeFeature>();
        if (bodyLimit is { IsReadOnly: false })
            bodyLimit.MaxRequestBodySize = MaxZoneFileBytes + formOverheadBytes;

        IFormCollection form;
        try
        {
            form = await request.ReadFormAsync(cancellationToken);
        }
        catch (InvalidDataException)
        {
            throw new ApiProblemException(ApiProblem.BadRequest("The upload couldn't be read."));
        }

        if (form.Files.GetFile("file") is not IFormFile file)
            throw new ApiProblemException(FieldProblem("file", "Choose a zone file."));

        await using Stream stream = file.OpenReadStream();
        return await ApiText.ReadAsync(stream, MaxZoneFileBytes, "The zone file", cancellationToken);
    }

    private static ApiProblem FieldProblem(string field, string message) =>
        ApiProblem.ValidationFailed(new Dictionary<string, string[]>(StringComparer.Ordinal) { [field] = [message] });
}
