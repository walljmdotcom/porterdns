#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DnsServerCore.Auth;
using DnsServerCore.Dns;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using TechnitiumLibrary.Net;

namespace DnsServerCore.Api;

/// <summary>
/// The server's settings under /api/v1/settings. Each section is one resource: GET returns it, and PUT replaces it
/// after checking every field, so a refused PUT changes nothing. A change applies to the running server and is in
/// porter.db before the response. Section: settings, view to read and modify to change.
/// </summary>
internal static class SettingsEndpoints
{
    public static void Map(RouteGroupBuilder api, IApiHost host)
    {
        RouteGroupBuilder settings = api.MapGroup("/settings").RequireSection(PermissionSection.Settings);
        SettingsStore store = new(host);

        RecursionSettingsEndpoints.Map(settings, store);
        CacheSettingsEndpoints.Map(settings, store);
        ServerSettingsEndpoints.Map(settings, store);
        EncryptedDnsSettingsEndpoints.Map(settings, store);
        RateLimitSettingsEndpoints.Map(settings, store);
        TsigKeySettingsEndpoints.Map(settings, store);
        ConsoleSettingsEndpoints.Map(settings, store);
        LoggingSettingsEndpoints.Map(settings, store);
        RebindingSettingsEndpoints.Map(settings, store);
        ForwarderSettingsEndpoints.Map(settings, store);
    }
}

/// <summary>What the settings sections share: one lock, so two changes never interleave, and the save.</summary>
internal sealed class SettingsStore
{
    public SettingsStore(IApiHost host)
    {
        Host = host;
    }

    public IApiHost Host { get; }

    public DnsServer Server => Host.DnsServer;

    /// <summary>Held from validating a PUT through saving it, so two changes never interleave.</summary>
    public SemaphoreSlim Gate { get; } = new(1, 1);

    public const string NoQuicMessage = "This system has no QUIC support. On Linux, install libmsquic.";

    /// <summary>Writes the settings to porter.db, then logs who changed what.</summary>
    public async Task SavedAsync(HttpContext context, string section)
    {
        await Host.SaveSettingsAsync();
        Logged(context, section);
    }

    /// <summary>Logs who changed a section whose owner has already saved it.</summary>
    public void Logged(HttpContext context, string section)
    {
        UserSession caller = ApiCaller.Require(context);
        Host.Log.Write(
            Host.GetClientEndPoint(context),
            "[" + caller.User.Username + "] " + section + " settings were updated."
        );
    }

    /// <summary>Whether this system can serve QUIC, which DNS over QUIC and HTTP/3 need.</summary>
    public static bool QuicSupported()
    {
        try
        {
            DnsServer.ValidateQuicSupport();
            return true;
        }
        catch (DnsServerException)
        {
            return false;
        }
    }
}

/// <summary>Reads text as a value, for the list checks in <see cref="FieldErrors"/>.</summary>
internal delegate bool TextParser<T>(string text, [NotNullWhen(true)] out T? value);

/// <summary>
/// Collects messages per request field while a PUT is checked. Each reader returns a usable value even when it adds
/// an error, so checking goes on and the response lists every bad field at once.
/// </summary>
internal sealed class FieldErrors
{
    public const string Required = "Required.";

    /// <summary>The engine writes each list's length in one byte.</summary>
    public const int MaxListLength = 255;

    /// <summary>The engine writes each text setting's length in one byte.</summary>
    public const int MaxTextLength = 255;

    /// <summary>The largest TTL RFC 2181 allows.</summary>
    public const long MaxTtl = int.MaxValue;

    private readonly Dictionary<string, List<string>> _errors = new(StringComparer.Ordinal);

    public bool Any => _errors.Count > 0;

    public bool Has(string field) => _errors.ContainsKey(field);

    public void Add(string field, string message)
    {
        if (!_errors.TryGetValue(field, out List<string>? messages))
        {
            messages = [];
            _errors[field] = messages;
        }

        messages.Add(message);
    }

    public ApiProblem ToProblem()
    {
        Dictionary<string, string[]> errors = new(_errors.Count, StringComparer.Ordinal);
        foreach (KeyValuePair<string, List<string>> field in _errors)
            errors[field.Key] = [.. field.Value];

        return ApiProblem.ValidationFailed(errors);
    }

    public bool Flag(bool? value, string field)
    {
        if (value is bool flag)
            return flag;

        Add(field, Required);
        return false;
    }

    public int Number(int? value, string field, int min, int max)
    {
        if (value is not int number)
        {
            Add(field, Required);
            return min;
        }

        if ((number < min) || (number > max))
        {
            Add(field, RangeMessage(min, max, max == int.MaxValue));
            return min;
        }

        return number;
    }

    public long Number(long? value, string field, long min, long max)
    {
        if (value is not long number)
        {
            Add(field, Required);
            return min;
        }

        if ((number < min) || (number > max))
        {
            Add(field, RangeMessage(min, max, max == long.MaxValue));
            return min;
        }

        return number;
    }

    /// <summary>A TTL in seconds, from 0 to <see cref="MaxTtl"/>.</summary>
    public uint Ttl(long? value, string field) => (uint)Number(value, field, 0, MaxTtl);

    /// <summary>Networks, such as 192.168.1.0/24 or a single address.</summary>
    public List<NetworkAddress> Networks(IReadOnlyList<string?>? values, string field) =>
        List(
            values,
            field,
            static (string text, [NotNullWhen(true)] out NetworkAddress? value) =>
                NetworkAddress.TryParse(text, out value),
            "isn't a network, such as 192.168.1.0/24 or 192.168.1.5."
        );

    /// <summary>Networks to allow, and networks to refuse written with a leading <c>!</c>.</summary>
    public List<NetworkAccessControl> AccessList(IReadOnlyList<string?>? values, string field) =>
        List(
            values,
            field,
            static (string text, [NotNullWhen(true)] out NetworkAccessControl? value) =>
                NetworkAccessControl.TryParse(text, out value),
            "isn't a network, such as 192.168.1.0/24, or one to refuse, such as !192.168.1.5."
        );

    /// <summary>A list of at most <see cref="MaxListLength"/> entries, each trimmed and parsed.</summary>
    public List<T> List<T>(IReadOnlyList<string?>? values, string field, TextParser<T> parse, string notValid)
    {
        List<T> parsed = [];
        if (values is null)
        {
            Add(field, Required);
            return parsed;
        }

        if (values.Count > MaxListLength)
        {
            Add(field, "List at most 255 entries.");
            return parsed;
        }

        foreach (string? value in values)
        {
            string text = value?.Trim() ?? "";
            if (text.Length == 0)
                Add(field, "Remove the empty entry.");
            else if (parse(text, out T? item))
                parsed.Add(item);
            else
                Add(field, "'" + Shorten(text) + "' " + notValid);
        }

        return parsed;
    }

    /// <summary>An HTTP header name: 1 to 255 token characters.</summary>
    public string HeaderName(string? value, string field)
    {
        string name = value?.Trim() ?? "";
        if ((name.Length is > 0 and <= MaxTextLength) && name.All(IsTokenChar))
            return name;

        Add(field, name.Length == 0 ? Required : "Enter a header name, such as X-Real-IP.");
        return name;
    }

    private static bool IsTokenChar(char c) =>
        char.IsAsciiLetterOrDigit(c) || "!#$%&'*+-.^_`|~".Contains(c, StringComparison.Ordinal);

    /// <summary>Text quoted back in a message, cut short so a long value can't fill the response.</summary>
    public static string Shorten(string text) => text.Length <= 64 ? text : text[..61] + "...";

    /// <summary>The range in words. A maximum that is the field type's own goes unsaid, since nothing can pass it.</summary>
    private static string RangeMessage(long min, long max, bool typeMax) =>
        typeMax
            ? string.Create(CultureInfo.InvariantCulture, $"Must be {min} or more.")
            : string.Create(CultureInfo.InvariantCulture, $"Must be from {min} to {max}.");
}
