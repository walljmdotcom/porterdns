#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace DnsServerCore.Data;

/// <summary>
/// Moves upstream's files out of the config folder once porter.db and history.db hold what they held: the auth,
/// settings, zone, scope, statistics, and blocking files. Nothing reads them after their import, and left in place
/// they look like live config. They go to the imported folder under their old paths, where a move back restores them
/// for upstream.
/// </summary>
/// <remarks>
/// The apps folder stays, since the server still runs the apps in it, and the downloaded block lists under
/// blocklists stay, since nothing was imported from them. So do certificate files, which are read again when they
/// change.
/// </remarks>
internal static class ImportedFiles
{
    public const string FolderName = "imported";

    private static readonly string[] ConfigFiles =
    [
        "auth.config",
        "signin.config",
        "dns.config",
        "webservice.config",
        "log.config",
        "allowed.config",
        "blocked.config",
        "blocklist.config",
    ];

    // Each folder upstream kept files in, with the patterns of the files it kept there. Zone files were in the
    // config folder itself before upstream gave them a folder.
    private static readonly (string Folder, string[] Patterns)[] FileFolders =
    [
        ("", ["*.zone"]),
        ("zones", ["*.zone"]),
        ("scopes", ["*.scope"]),
        ("stats", ["*.stat", "*.dstat"]),
    ];

    /// <summary>
    /// Moves every upstream file found, and removes the zones, scopes, and stats folders this leaves empty. Call it
    /// after every import has run, since a file moved before its import would never be imported.
    /// </summary>
    /// <returns>The files moved, as paths under the config folder.</returns>
    /// <remarks>
    /// A file that can't be moved is logged and left where it is, as on a read-only config folder: it does no harm
    /// there, and the server must still start.
    /// </remarks>
    public static List<string> MoveAside(string configFolder, LogManager log)
    {
        List<string> found = [.. ConfigFiles.Where(file => File.Exists(Path.Combine(configFolder, file)))];

        foreach ((string folder, string[] patterns) in FileFolders)
        {
            string path = Path.Combine(configFolder, folder);
            if (!Directory.Exists(path))
                continue;

            foreach (string pattern in patterns)
            {
                found.AddRange(
                    Directory.GetFiles(path, pattern, SearchOption.TopDirectoryOnly)
                        .Select(file => Path.Combine(folder, Path.GetFileName(file)))
                        .Order(StringComparer.Ordinal)
                );
            }
        }

        List<string> moved = [];
        foreach (string file in found)
        {
            try
            {
                string target = FreeTarget(Path.Combine(configFolder, FolderName, file));
                Directory.CreateDirectory(Path.GetDirectoryName(target) ?? configFolder);
                File.Move(Path.Combine(configFolder, file), target);
                moved.Add(file);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                log.Write("DNS Server could not move the imported file '" + file + "' aside. It is not read.", ex);
            }
        }

        foreach ((string folder, string[] _) in FileFolders)
        {
            string path = Path.Combine(configFolder, folder);
            if ((folder.Length > 0) && Directory.Exists(path) && !Directory.EnumerateFileSystemEntries(path).Any())
            {
                try
                {
                    Directory.Delete(path);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    log.Write("DNS Server could not remove the empty folder '" + path + "'.", ex);
                }
            }
        }

        if (moved.Count > 0)
        {
            log.Write(
                "DNS Server moved " + moved.Count + " imported files from '" + configFolder + "' to '"
                + Path.Combine(configFolder, FolderName) + "'. porter.db and history.db hold what they held, and "
                + "nothing reads them: " + string.Join(", ", moved) + "."
            );
        }

        return moved;
    }

    /// <summary>The path, or the path with the first number after it that names no file, when one is there already.
    /// </summary>
    private static string FreeTarget(string path)
    {
        string target = path;
        for (int copy = 2; File.Exists(target); copy++)
            target = path + "." + copy;

        return target;
    }
}
