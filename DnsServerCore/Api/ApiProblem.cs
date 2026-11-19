#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using DnsServerCore.Auth;
using Microsoft.AspNetCore.Http;

namespace DnsServerCore.Api;

/// <summary>
/// An RFC 9457 problem details response. <see cref="Code"/> is the stable part clients branch on; the title and
/// detail are for people. Engine exception messages never go in one.
/// </summary>
internal sealed class ApiProblem : IResult
{
    public const string ContentType = "application/problem+json";

    private ApiProblem(
        int status,
        string code,
        string title,
        IReadOnlyDictionary<string, string[]>? errors = null,
        JsonObject? extensions = null,
        int? retryAfterSeconds = null
    )
    {
        Status = status;
        Code = code;
        Title = title;
        Errors = errors;
        Extensions = extensions;
        RetryAfterSeconds = retryAfterSeconds;
    }

    public int Status { get; }

    public string Code { get; }

    public string Title { get; }

    public string? Detail { get; init; }

    /// <summary>Messages per request field, or null when no field is at fault.</summary>
    public IReadOnlyDictionary<string, string[]>? Errors { get; }

    /// <summary>Fields a code adds, written after the standard ones.</summary>
    public JsonObject? Extensions { get; }

    /// <summary>Also sent as the Retry-After header.</summary>
    public int? RetryAfterSeconds { get; }

    public static ApiProblem BadRequest(string title) => new(StatusCodes.Status400BadRequest, "bad-request", title);

    public static ApiProblem Unauthenticated() =>
        new(StatusCodes.Status401Unauthorized, "unauthenticated", "Sign in to continue.");

    public static ApiProblem InvalidCredentials(string title, int attemptsLeft) =>
        new(
            StatusCodes.Status401Unauthorized,
            "invalid-credentials",
            title,
            extensions: new JsonObject { ["attemptsLeft"] = attemptsLeft }
        );

    public static ApiProblem TotpRequired() =>
        new(StatusCodes.Status401Unauthorized, "totp-required", "Enter the code from your authenticator app.");

    /// <param name="zone">The zone whose grant is missing, or null for a section grant.</param>
    public static ApiProblem Forbidden(PermissionSection section, PermissionFlag flag, string? zone = null) =>
        new(
            StatusCodes.Status403Forbidden,
            "forbidden",
            "You don't have permission to do that.",
            extensions: new JsonObject
            {
                ["required"] = new JsonObject
                {
                    ["section"] = ApiSections.NameOf(section),
                    ["flag"] = ApiSections.NameOf(flag),
                    ["zone"] = zone,
                },
            }
        );

    /// <summary>
    /// An API token asked to change who has access, which only a console session may do. No grant would help, so
    /// <c>required</c> is null.
    /// </summary>
    public static ApiProblem SessionRequired() =>
        new(
            StatusCodes.Status403Forbidden,
            "forbidden",
            "An API token can't do that. Sign in to the console.",
            extensions: new JsonObject { ["required"] = null }
        );

    public static ApiProblem Conflict(string title) => new(StatusCodes.Status409Conflict, "conflict", title);

    /// <summary>A port or address the change needs can't be bound. <paramref name="errors"/> names the field.</summary>
    public static ApiProblem PortInUse(string title, IReadOnlyDictionary<string, string[]>? errors = null) =>
        new(StatusCodes.Status409Conflict, "port-in-use", title, errors);

    public static ApiProblem CsrfRejected() =>
        new(StatusCodes.Status403Forbidden, "csrf-rejected", "The request didn't come from this console.");

    public static ApiProblem AccountDisabled() =>
        new(StatusCodes.Status403Forbidden, "account-disabled", "This account is disabled.");

    public static ApiProblem NotFound() => new(StatusCodes.Status404NotFound, "not-found", "Nothing is here.");

    public static ApiProblem TooLarge() =>
        new(StatusCodes.Status413PayloadTooLarge, "too-large", "The request body is too large.");

    public static ApiProblem UnsupportedMediaType(string title = "Send the body as application/json.") =>
        new(StatusCodes.Status415UnsupportedMediaType, "unsupported-media-type", title);

    public static ApiProblem ValidationFailed(IReadOnlyDictionary<string, string[]>? errors, string? title = null) =>
        new(
            StatusCodes.Status422UnprocessableEntity,
            "validation-failed",
            title ?? "Some fields are invalid.",
            errors
        );

    public static ApiProblem LockedOut(int retryAfterSeconds) =>
        new(
            StatusCodes.Status429TooManyRequests,
            "locked-out",
            "Too many failed sign-ins from this address.",
            extensions: new JsonObject { ["retryAfterSeconds"] = retryAfterSeconds },
            retryAfterSeconds: retryAfterSeconds
        );

    /// <param name="at">When it happened, so the server log line can be found.</param>
    public static ApiProblem Internal(DateTime at) =>
        new(
            StatusCodes.Status500InternalServerError,
            "internal",
            "Something went wrong on the server.",
            extensions: new JsonObject { ["at"] = ApiJson.FormatTimestamp(at) }
        );

    /// <summary>
    /// The DNS server a lookup asked gave no usable answer: it timed out, refused the connection, failed TLS, or sent
    /// something that isn't a DNS message. The title says which, in words of our own.
    /// </summary>
    public static ApiProblem LookupFailed(string title) =>
        new(StatusCodes.Status502BadGateway, "lookup-failed", title);

    public static ApiProblem Unavailable(string title) =>
        new(StatusCodes.Status503ServiceUnavailable, "unavailable", title);

    public async Task ExecuteAsync(HttpContext httpContext)
    {
        HttpResponse response = httpContext.Response;
        response.StatusCode = Status;
        response.ContentType = ContentType;
        response.Headers.CacheControl = "no-store";

        if (RetryAfterSeconds is int seconds)
            response.Headers.RetryAfter = seconds.ToString(CultureInfo.InvariantCulture);

        using (Utf8JsonWriter writer = new(response.BodyWriter))
            WriteTo(writer);

        await response.BodyWriter.FlushAsync(httpContext.RequestAborted);
    }

    public void WriteTo(Utf8JsonWriter writer)
    {
        writer.WriteStartObject();
        writer.WriteNumber("status", Status);
        writer.WriteString("code", Code);
        writer.WriteString("title", Title);
        writer.WriteString("detail", Detail);

        if (Errors is null)
        {
            writer.WriteNull("errors");
        }
        else
        {
            writer.WriteStartObject("errors");

            foreach (KeyValuePair<string, string[]> field in Errors)
            {
                writer.WriteStartArray(field.Key);

                foreach (string message in field.Value)
                    writer.WriteStringValue(message);

                writer.WriteEndArray();
            }

            writer.WriteEndObject();
        }

        if (Extensions is not null)
        {
            foreach (KeyValuePair<string, JsonNode?> field in Extensions)
            {
                writer.WritePropertyName(field.Key);

                if (field.Value is null)
                    writer.WriteNullValue();
                else
                    field.Value.WriteTo(writer);
            }
        }

        writer.WriteEndObject();
    }
}

/// <summary>Ends a request with a problem response from code below the endpoint, such as body parsing.</summary>
internal sealed class ApiProblemException : Exception
{
    public ApiProblemException(ApiProblem problem)
        : base(problem.Title)
    {
        Problem = problem;
    }

    public ApiProblem Problem { get; }
}
