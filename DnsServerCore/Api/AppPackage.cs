#nullable enable

using System;
using System.IO;
using System.IO.Compression;

namespace DnsServerCore.Api;

/// <summary>What an app upload needs beyond every zip upload's checks: a folder name, and code to load.</summary>
internal static class AppPackage
{
    private static readonly char[] InvalidNameChars = Path.GetInvalidFileNameChars();

    /// <summary>Why the zip holds no app, or null when it holds an assembly to load.</summary>
    public static string? HasAssembly(ZipArchive archive)
    {
        foreach (ZipArchiveEntry entry in archive.Entries)
        {
            if (entry.FullName.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                return null;
        }

        return "The zip holds no app assembly (.dll).";
    }

    /// <summary>Why an app name can't be a folder name, or null when it can.</summary>
    public static string? NameError(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return "Enter a name.";

        if (name.Length > 100)
            return "Use at most 100 characters.";

        if ((name == ".") || (name == ".."))
            return "Choose another name.";

        foreach (char c in name)
        {
            if (char.IsControl(c) || (c is '/' or '\\' or ':') || (Array.IndexOf(InvalidNameChars, c) >= 0))
                return "A name can't hold /, \\, :, or control characters.";
        }

        return null;
    }
}
