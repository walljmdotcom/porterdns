#nullable enable

using System;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;

namespace DnsServerCore.Api;

/// <summary>
/// The /api/v1 JSON conventions: camelCase names, lowerCamel enum strings, RFC 3339 UTC timestamps with
/// milliseconds, and every field written even when null. The old API writes its own JSON and doesn't use these.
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

[JsonSerializable(typeof(LocalSignInRequest))]
[JsonSerializable(typeof(PasswordChangeRequest))]
[JsonSerializable(typeof(MeResponse))]
internal sealed partial class ApiJsonContext : JsonSerializerContext;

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
