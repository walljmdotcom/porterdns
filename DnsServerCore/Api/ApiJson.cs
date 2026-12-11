#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;

namespace DnsServerCore.Api;

/// <summary>
/// The /api/v1 JSON conventions: camelCase names, lowerCamel enum strings, RFC 3339 UTC timestamps with
/// milliseconds, and every field written even when null.
/// </summary>
internal static class ApiJson
{
    public const string TimestampFormat ="yyyy-MM-dd'T'HH:mm:ss.fff'Z'";

    public static JsonSerializerOptions Options { get; } = CreateOptions();

    public static JsonTypeInfo<T> TypeInfo<T>() => (JsonTypeInfo<T>)Options.GetTypeInfo(typeof(T));

    public static IResult Ok<T>(T value) => TypedResults.Json(value, TypeInfo<T>());

    public static string FormatTimestamp(DateTime value) =>
        value.ToUniversalTime().ToString(TimestampFormat, CultureInfo.InvariantCulture);

    /// <summary>Reads a JSON object body, ending the request with 415 or 400 when it isn't one.</summary>
    public static async Task<T> ReadBodyAsync<T>(HttpRequest request, CancellationToken cancellationToken)
        where T : class
    {
        if (!request.HasJsonContentType())
            throw new ApiProblemException(ApiProblem.UnsupportedMediaType());

        T? body;
        try
        {
            body = await request.ReadFromJsonAsync(TypeInfo<T>(), cancellationToken);
        }
        catch (JsonException)
        {
            throw new ApiProblemException(ApiProblem.BadRequest("The body isn't valid JSON."));
        }

        return body ?? throw new ApiProblemException(ApiProblem.BadRequest("The body must be a JSON object."));
    }

    /// <summary>
    /// Reads an RFC 7396 merge patch, keeping which fields are absent and which are null. Ends the request with 415
    /// or 400 when the body isn't a JSON object.
    /// </summary>
    public static async Task<MergePatch> ReadMergePatchAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        if (!request.HasJsonContentType())
            throw new ApiProblemException(ApiProblem.UnsupportedMediaType());

        JsonNode? body;
        try
        {
            body = await JsonNode.ParseAsync(request.Body, cancellationToken: cancellationToken);
        }
        catch (JsonException)
        {
            throw new ApiProblemException(ApiProblem.BadRequest("The body isn't valid JSON."));
        }

        return body is JsonObject patch
            ? new MergePatch(patch)
            : throw new ApiProblemException(ApiProblem.BadRequest("The body must be a JSON object."));
    }

    public static IResult Created<T>(T value) =>
        TypedResults.Json(value, TypeInfo<T>(), statusCode: StatusCodes.Status201Created);

    private static JsonSerializerOptions CreateOptions()
    {
        JsonSerializerOptions options = new(JsonSerializerDefaults.Web)
        {
            TypeInfoResolver = ApiJsonContext.Default,
            DefaultIgnoreCondition = JsonIgnoreCondition.Never,
            NumberHandling = JsonNumberHandling.Strict,
        };

        options.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false));
        options.Converters.Add(new Rfc3339DateTimeConverter());
        options.MakeReadOnly();

        return options;
    }
}

/// <summary>
/// A merge patch body. Each getter reports a field that is present but of the wrong type in
/// <see cref="Errors"/>, and an absent field as not present.
/// </summary>
internal sealed class MergePatch
{
    private readonly JsonObject _body;

    public MergePatch(JsonObject body)
    {
        _body = body;
    }

    /// <summary>Messages per field, ready for a 422.</summary>
    public Dictionary<string, string[]> Errors { get; } = new(StringComparer.Ordinal);

    public bool Has(string name) => _body.ContainsKey(name);

    /// <summary>Reads a string field. Null is a value only when <paramref name="nullable"/> is set.</summary>
    /// <returns>Whether the field is present and valid.</returns>
    public bool TryGetString(string name, bool nullable, out string? value)
    {
        value = null;
        if (!_body.TryGetPropertyValue(name, out JsonNode? node))
            return false;

        if (node is null)
        {
            if (!nullable)
                Errors[name] = ["Can't be null."];

            return nullable;
        }

        if ((node.GetValueKind() != JsonValueKind.String) || (node.GetValue<string>() is not string text))
        {
            Errors[name] = ["Must be a string."];
            return false;
        }

        value = text;
        return true;
    }

    /// <returns>Whether the field is present and a boolean.</returns>
    public bool TryGetBoolean(string name, out bool value)
    {
        value = false;
        if (!_body.TryGetPropertyValue(name, out JsonNode? node))
            return false;

        if (node?.GetValueKind() is not (JsonValueKind.True or JsonValueKind.False))
        {
            Errors[name] = ["Must be true or false."];
            return false;
        }

        value = node.GetValue<bool>();
        return true;
    }

    /// <returns>Whether the field is present and a whole number that fits an <see cref="int"/>.</returns>
    public bool TryGetInt32(string name, out int value)
    {
        value = 0;
        if (!_body.TryGetPropertyValue(name, out JsonNode? node))
            return false;

        if ((node?.GetValueKind() != JsonValueKind.Number) || (node is not JsonValue number)
            || !number.TryGetValue(out value))
        {
            Errors[name] = ["Must be a whole number."];
            return false;
        }

        return true;
    }

    /// <summary>
    /// Reads an RFC 3339 time, as a create body would, converted to UTC. Null is a value only when
    /// <paramref name="nullable"/> is set.
    /// </summary>
    /// <returns>Whether the field is present and valid.</returns>
    public bool TryGetTimestamp(string name, bool nullable, out DateTime? value)
    {
        value = null;
        if (!_body.TryGetPropertyValue(name, out JsonNode? node))
            return false;

        if (node is null)
        {
            if (!nullable)
                Errors[name] = ["Can't be null."];

            return nullable;
        }

        if ((node.GetValueKind() == JsonValueKind.String) && TryReadTimestamp(node, out DateTime time))
        {
            value = time;
            return true;
        }

        Errors[name] = ["Must be an RFC 3339 time."];
        return false;
    }

    /// <summary>Reads a time with the converter create bodies use.</summary>
    private static bool TryReadTimestamp(JsonNode node, out DateTime value)
    {
        value = default;
        try
        {
            value = node.Deserialize(ApiJson.TypeInfo<DateTime>());
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    /// <summary>Reads an object field, which can't be null.</summary>
    /// <returns>Whether the field is present and an object.</returns>
    public bool TryGetObject(string name, [NotNullWhen(true)] out JsonObject? value)
    {
        value = null;
        if (!_body.TryGetPropertyValue(name, out JsonNode? node))
            return false;

        if (node is not JsonObject found)
        {
            Errors[name] = [node is null ? "Can't be null." : "Must be an object."];
            return false;
        }

        value = found;
        return true;
    }

    /// <returns>Whether the field is present and an array of strings.</returns>
    public bool TryGetStrings(string name, out List<string> values)
    {
        values = [];
        if (!_body.TryGetPropertyValue(name, out JsonNode? node))
            return false;

        if (node is not JsonArray array)
        {
            Errors[name] = ["Must be an array of strings."];
            return false;
        }

        foreach (JsonNode? item in array)
        {
            if ((item?.GetValueKind() != JsonValueKind.String) || (item.GetValue<string>() is not string text))
            {
                Errors[name] = ["Must be an array of strings."];
                return false;
            }

            values.Add(text);
        }

        return true;
    }
}

[JsonSerializable(typeof(LocalSignInRequest))]
[JsonSerializable(typeof(PasswordChangeRequest))]
[JsonSerializable(typeof(MeResponse))]
[JsonSerializable(typeof(AuthMethodsResponse))]
[JsonSerializable(typeof(TotpSetupResponse))]
[JsonSerializable(typeof(TotpConfirmRequest))]
[JsonSerializable(typeof(CreateTokenRequest))]
[JsonSerializable(typeof(TokenResponse))]
[JsonSerializable(typeof(CreatedTokenResponse))]
[JsonSerializable(typeof(ItemsResponse<TokenResponse>))]
[JsonSerializable(typeof(ItemsResponse<SessionResponse>))]
[JsonSerializable(typeof(CreateUserRequest))]
[JsonSerializable(typeof(UserDetailResponse))]
[JsonSerializable(typeof(ItemsResponse<UserResponse>))]
[JsonSerializable(typeof(CreateGroupRequest))]
[JsonSerializable(typeof(GroupDetailResponse))]
[JsonSerializable(typeof(ItemsResponse<GroupResponse>))]
[JsonSerializable(typeof(GrantsRequest))]
[JsonSerializable(typeof(GrantsResponse))]
[JsonSerializable(typeof(ItemsResponse<GrantsResponse>))]
[JsonSerializable(typeof(SignInSettingsRequest))]
[JsonSerializable(typeof(SignInSettingsResponse))]
[JsonSerializable(typeof(NoticeEvent))]
[JsonSerializable(typeof(ItemsResponse<ServerLogFileResponse>))]
[JsonSerializable(typeof(ServerLogPageResponse))]
[JsonSerializable(typeof(SystemResponse))]
[JsonSerializable(typeof(LookupResponse))]
[JsonSerializable(typeof(CachePageResponse))]
[JsonSerializable(typeof(CacheFlushResponse))]
[JsonSerializable(typeof(RecursionSettingsRequest))]
[JsonSerializable(typeof(RecursionSettingsResponse))]
[JsonSerializable(typeof(CacheSettingsRequest))]
[JsonSerializable(typeof(CacheSettingsResponse))]
[JsonSerializable(typeof(ServerSettingsRequest))]
[JsonSerializable(typeof(ServerSettingsResponse))]
[JsonSerializable(typeof(EncryptedDnsSettingsRequest))]
[JsonSerializable(typeof(EncryptedDnsSettingsResponse))]
[JsonSerializable(typeof(RateLimitSettingsRequest))]
[JsonSerializable(typeof(RateLimitSettingsResponse))]
[JsonSerializable(typeof(TsigKeysRequest))]
[JsonSerializable(typeof(TsigKeysResponse))]
[JsonSerializable(typeof(TsigKeysReplacedResponse))]
[JsonSerializable(typeof(WebSettingsRequest))]
[JsonSerializable(typeof(WebSettingsResponse))]
[JsonSerializable(typeof(BackupInspectResponse))]
[JsonSerializable(typeof(BackupRestoreResponse))]
[JsonSerializable(typeof(ZoneResponse))]
[JsonSerializable(typeof(ItemsResponse<ZoneResponse>))]
[JsonSerializable(typeof(CreateZoneRequest))]
[JsonSerializable(typeof(CloneZoneRequest))]
[JsonSerializable(typeof(ConvertZoneRequest))]
[JsonSerializable(typeof(ZoneImportResponse))]
[JsonSerializable(typeof(ZoneOptionsRequest))]
[JsonSerializable(typeof(ZoneOptionsResponse))]
[JsonSerializable(typeof(RecordRequest))]
[JsonSerializable(typeof(RecordResponse))]
[JsonSerializable(typeof(RecordPageResponse))]
[JsonSerializable(typeof(AddressRecordData))]
[JsonSerializable(typeof(NsRecordData))]
[JsonSerializable(typeof(TargetRecordData))]
[JsonSerializable(typeof(MxRecordData))]
[JsonSerializable(typeof(TxtRecordData))]
[JsonSerializable(typeof(RpRecordData))]
[JsonSerializable(typeof(SrvRecordData))]
[JsonSerializable(typeof(NaptrRecordData))]
[JsonSerializable(typeof(DsRecordData))]
[JsonSerializable(typeof(SshfpRecordData))]
[JsonSerializable(typeof(TlsaRecordData))]
[JsonSerializable(typeof(SvcbRecordData))]
[JsonSerializable(typeof(UriRecordData))]
[JsonSerializable(typeof(CaaRecordData))]
[JsonSerializable(typeof(HinfoRecordData))]
[JsonSerializable(typeof(SoaRecordData))]
[JsonSerializable(typeof(FwdRecordData))]
[JsonSerializable(typeof(FwdRecordResponse))]
[JsonSerializable(typeof(AppRecordData))]
[JsonSerializable(typeof(RdataHexRecordData))]
[JsonSerializable(typeof(DnskeyRecordData))]
[JsonSerializable(typeof(RrsigRecordData))]
[JsonSerializable(typeof(NsecRecordData))]
[JsonSerializable(typeof(Nsec3RecordData))]
[JsonSerializable(typeof(Nsec3ParamRecordData))]
[JsonSerializable(typeof(DnssecResponse))]
[JsonSerializable(typeof(DnssecKeyResponse))]
[JsonSerializable(typeof(DnssecSignRequest))]
[JsonSerializable(typeof(DnssecPropertiesRequest))]
[JsonSerializable(typeof(DnssecKeyRequest))]
[JsonSerializable(typeof(DnssecKeyUpdateRequest))]
[JsonSerializable(typeof(ItemsResponse<DsKeyResponse>))]
[JsonSerializable(typeof(DeviceResponse))]
[JsonSerializable(typeof(ItemsResponse<DeviceResponse>))]
[JsonSerializable(typeof(VendorRegistryResponse))]
[JsonSerializable(typeof(DhcpScopeRequest))]
[JsonSerializable(typeof(DhcpScopeResponse))]
[JsonSerializable(typeof(ItemsResponse<DhcpScopeSummaryResponse>))]
[JsonSerializable(typeof(ItemsResponse<DhcpLeaseResponse>))]
[JsonSerializable(typeof(DhcpReservationRequest))]
[JsonSerializable(typeof(DhcpReservationChangeRequest))]
[JsonSerializable(typeof(DhcpReservationResponse))]
[JsonSerializable(typeof(ItemsResponse<DhcpReservationResponse>))]
[JsonSerializable(typeof(ItemsResponse<DhcpDeclinedAddressResponse>))]
[JsonSerializable(typeof(BlockingListRequest))]
[JsonSerializable(typeof(BlockingListPatch))]
[JsonSerializable(typeof(BlockingListResponse))]
[JsonSerializable(typeof(ItemsResponse<BlockingListResponse>))]
[JsonSerializable(typeof(ItemsResponse<BlockingListPresetResponse>))]
[JsonSerializable(typeof(BlockingGroupRequest))]
[JsonSerializable(typeof(BlockingGroupResponse))]
[JsonSerializable(typeof(ItemsResponse<BlockingGroupResponse>))]
[JsonSerializable(typeof(BlockingRuleRequest))]
[JsonSerializable(typeof(BlockingRuleResponse))]
[JsonSerializable(typeof(BlockingRulePageResponse))]
[JsonSerializable(typeof(BlockingRuleImportRequest))]
[JsonSerializable(typeof(BlockingRuleImportResponse))]
[JsonSerializable(typeof(List<BlockingRuleExport>))]
[JsonSerializable(typeof(ItemsResponse<BlockingCheckResponse>))]
[JsonSerializable(typeof(BlockingSettingsRequest))]
[JsonSerializable(typeof(BlockingSettingsResponse))]
[JsonSerializable(typeof(BlockingPauseRequest))]
[JsonSerializable(typeof(BlockingPauseResponse))]
[JsonSerializable(typeof(QueryResponse))]
[JsonSerializable(typeof(QueryPageResponse))]
[JsonSerializable(typeof(QueryCountsResponse))]
[JsonSerializable(typeof(QueryDomainPageResponse))]
[JsonSerializable(typeof(List<QueryAnswerResponse>))]
[JsonSerializable(typeof(StatsResponse))]
[JsonSerializable(typeof(StatsDomainResponse))]
[JsonSerializable(typeof(ItemsResponse<StatsTopItem>))]
[JsonSerializable(typeof(ItemsResponse<ForwardingRuleRequest?>))]
[JsonSerializable(typeof(ItemsResponse<ForwardingRuleResponse>))]
[JsonSerializable(typeof(ForwarderSettingsRequest))]
[JsonSerializable(typeof(ForwarderSettingsResponse))]
[JsonSerializable(typeof(ItemsResponse<ForwarderHealthResponse>))]
[JsonSerializable(typeof(ItemsResponse<ForwarderPresetResponse>))]
[JsonSerializable(typeof(RebindingSettingsRequest))]
[JsonSerializable(typeof(RebindingSettingsResponse))]
[JsonSerializable(typeof(LoggingSettingsRequest))]
[JsonSerializable(typeof(LoggingSettingsResponse))]
internal sealed partial class ApiJsonContext : JsonSerializerContext;

/// <summary>A small collection, returned whole.</summary>
internal sealed record ItemsResponse<T>(IReadOnlyList<T> Items);

/// <summary>Writes UTC with millisecond precision; reads any RFC 3339 time and converts it to UTC.</summary>
internal sealed class Rfc3339DateTimeConverter : JsonConverter<DateTime>
{
    public override DateTime Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        reader.GetDateTimeOffset().UtcDateTime;

    public override void Write(Utf8JsonWriter writer, DateTime value, JsonSerializerOptions options)
    {
        Span<char> buffer = stackalloc char[24];
        DateTime utc = value.ToUniversalTime();
        if (!utc.TryFormat(buffer, out int written, ApiJson.TimestampFormat, CultureInfo.InvariantCulture))
            throw new FormatException("A timestamp didn't fit its buffer.");

        writer.WriteStringValue(buffer[..written]);
    }
}
