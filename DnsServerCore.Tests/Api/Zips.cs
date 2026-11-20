using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace DnsServerCore.Tests.Api;

/// <summary>The zips API tests upload: an app, a backup, and files an upload must refuse.</summary>
internal static class Zips
{
    /// <summary>A config DnsRebindingProtectionApp accepts.</summary>
    public const string RebindingConfig = """
        {
          "enableProtection": true,
          "bypassNetworks": [],
          "privateNetworks": ["10.0.0.0/8"],
          "privateDomains": ["home.arpa"]
        }
        """;

    private static readonly string[] RebindingFiles =
        ["DnsRebindingProtectionApp.dll", "DnsRebindingProtectionApp.deps.json", "TechnitiumLibrary.IO.dll"];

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

    /// <summary>
    /// DnsRebindingProtectionApp, built with the solution, and <see cref="RebindingConfig"/>, plus an entry at
    /// <paramref name="extra"/> when given.
    /// </summary>
    public static byte[] RebindingApp(string? extra = null)
    {
        List<(string, byte[])> entries = [("dnsApp.config", Encoding.UTF8.GetBytes(RebindingConfig))];
        entries.AddRange(BuiltFiles("DnsRebindingProtectionAppOutput", RebindingFiles));

        if (extra is not null)
            entries.Add((extra, "planted"u8.ToArray()));

        return Of([.. entries]);
    }

    /// <summary>AutoPtrApp, built with the solution, whose class <c>AutoPtr.App</c> answers APP records.</summary>
    public static byte[] AutoPtrApp() =>
        Of([.. BuiltFiles("AutoPtrAppOutput", ["AutoPtrApp.dll", "AutoPtrApp.deps.json", "TechnitiumLibrary.IO.dll"])]);

    /// <summary>Files from an app's build output, whose folder the test assembly names under a metadata key.</summary>
    private static IEnumerable<(string, byte[])> BuiltFiles(string outputKey, string[] files)
    {
        string output = typeof(Zips).Assembly
            .GetCustomAttributes<AssemblyMetadataAttribute>()
            .Single(attribute => attribute.Key == outputKey)
            .Value ?? throw new InvalidOperationException("No path to the app's build output.");

        return files.Select(file => (file, File.ReadAllBytes(Path.Combine(output, file))));
    }

    /// <summary>The entries of a zip, by full name.</summary>
    public static string[] EntriesOf(byte[] zip)
    {
        using ZipArchive archive = new(new MemoryStream(zip), ZipArchiveMode.Read);
        return [.. archive.Entries.Select(static entry => entry.FullName).Order(StringComparer.Ordinal)];
    }
}

/// <summary>Zeros, as a stream that does or doesn't report its length, so a large upload costs no memory.</summary>
internal sealed class ZeroStream : Stream
{
    private readonly long _length;
    private readonly bool _seekable;
    private long _position;

    public ZeroStream(long length, bool seekable)
    {
        _length = length;
        _seekable = seekable;
    }

    public override bool CanRead => true;

    public override bool CanSeek => _seekable;

    public override bool CanWrite => false;

    public override long Length => _seekable ? _length : throw new NotSupportedException();

    public override long Position
    {
        get => _position;
        set => _position = _seekable ? value : throw new NotSupportedException();
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        int n = (int)Math.Min(count, _length - _position);
        Array.Clear(buffer, offset, n);
        _position += n;
        return n;
    }

    public override Task<int> ReadAsync(
        byte[] buffer,
        int offset,
        int count,
        CancellationToken cancellationToken
    ) => Task.FromResult(Read(buffer, offset, count));

    public override long Seek(long offset, SeekOrigin origin)
    {
        if (!_seekable)
            throw new NotSupportedException();

        _position = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => _position + offset,
            _ => _length + offset,
        };
        return _position;
    }

    public override void Flush()
    {
    }

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
