#nullable enable

using System;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;

namespace DnsServerCore.Api;

/// <summary>
/// Single sign-on for the new console. The OIDC handler and its /sso/callback path are shared with the old console;
/// a sign-in started from /api/v1 carries its return path in the protected state, and that marks it as the new
/// console's.
/// </summary>
internal static class ConsoleSso
{
    public const string ConsoleRoot = "/console/";

    private const string ReturnItem = "porter.consoleReturn";

    private static readonly object ReturnPathKey = new();

    public static void SetReturnPath(AuthenticationProperties properties, string returnPath) =>
        properties.Items[ReturnItem] = returnPath;

    /// <summary>The console path a sign-in returns to, or null for a sign-in the old console started.</summary>
    public static string? ReturnPathOf(AuthenticationProperties? properties) =>
        (properties is not null) && properties.Items.TryGetValue(ReturnItem, out string? returnPath)
        && IsConsolePath(returnPath)
            ? returnPath
            : null;

    /// <summary>
    /// Keeps a callback's console return path for the rest of the request, since the authentication-failed event
    /// gets no properties of its own.
    /// </summary>
    public static void RememberReturnPath(HttpContext context, AuthenticationProperties? properties)
    {
        if (ReturnPathOf(properties) is string returnPath)
            context.Items[ReturnPathKey] = returnPath;
    }

    public static string? RememberedReturnPath(HttpContext context) => context.Items[ReturnPathKey] as string;

    /// <summary>Where a failed sign-in sends the browser, with the message in the fragment.</summary>
    public static string ErrorLocation(string? consoleReturnPath, string message) =>
        (consoleReturnPath is null ? "/" : ConsoleRoot) + "#error=" + Uri.EscapeDataString(message);

    /// <summary>
    /// A same-origin path under /console/, with no scheme, host, backslash, or dot segment that could lead the
    /// redirect anywhere else.
    /// </summary>
    public static bool IsConsolePath(string? path)
    {
        if ((path is null) || !path.StartsWith(ConsoleRoot, StringComparison.Ordinal))
            return false;

        if (path.Contains("//", StringComparison.Ordinal) || path.Contains('\\', StringComparison.Ordinal))
            return false;

        foreach (char c in path)
        {
            if (char.IsControl(c))
                return false;
        }

        string pathOnly = path.Split(['?', '#'], 2)[0];
        foreach (string segment in pathOnly.Split('/'))
        {
            if (segment is "." or ".." || segment.Contains('%', StringComparison.Ordinal))
                return false;
        }

        return true;
    }
}
