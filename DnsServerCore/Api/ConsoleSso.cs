#nullable enable

using System;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;

namespace DnsServerCore.Api;

/// <summary>
/// Single sign-on for the console. A sign-in started from /api/v1 carries the console path to return to in the
/// OIDC handler's protected state, and comes back through the handler's /sso/callback path.
/// </summary>
internal static class ConsoleSso
{
    public const string ConsoleRoot = "/";

    private const string ReturnItem = "porter.consoleReturn";

    public static void SetReturnPath(AuthenticationProperties properties, string returnPath) =>
        properties.Items[ReturnItem] = returnPath;

    /// <summary>The console path a sign-in returns to, or null when the sign-in carries none.</summary>
    public static string? ReturnPathOf(AuthenticationProperties? properties) =>
        (properties is not null) && properties.Items.TryGetValue(ReturnItem, out string? returnPath)
        && IsConsolePath(returnPath)
            ? returnPath
            : null;

    /// <summary>
    /// Where a failed sign-in sends the browser: the console's first page, whatever page it came from, with the
    /// message in the fragment.
    /// </summary>
    public static string ErrorLocation(string message) => ConsoleRoot + "#error=" + Uri.EscapeDataString(message);

    /// <summary>
    /// A same-origin console path, outside /api and /sso, with no scheme, host, backslash, or dot segment that could
    /// lead the redirect anywhere else.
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

        return !ConsoleFiles.IsServerPath(pathOnly);
    }
}
