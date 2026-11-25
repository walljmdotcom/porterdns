using System;
using System.IO;
using System.IO.Compression;
using System.Linq;

namespace DnsServerCore.Tests.Api;

/// <summary>The zips API tests upload: a backup, and files an upload must refuse.</summary>
internal static class Zips
{
    public static byte[] Of(params (string Name, byte[] Content)[] entries)
    {
        using MemoryStream stream = new();
        using (ZipArchive zip = new(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach ((string name, byte[] content) in entries)
            {
                using Stream entry = zip.CreateEntry(name).Open();
                entry.Write(content);
            }
        }

        return stream.ToArray();
    }

    /// <summary>The entries of a zip, by full name.</summary>
    public static string[] EntriesOf(byte[] zip)
    {
        using ZipArchive archive = new(new MemoryStream(zip), ZipArchiveMode.Read);
        return [.. archive.Entries.Select(static entry => entry.FullName).Order(StringComparer.Ordinal)];
    }
}
