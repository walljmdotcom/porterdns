using System;
using System.IO;
using System.Text;

namespace DnsServerCore.Tests;

/// <summary>
/// A throwaway server config folder. It starts with an upstream log.config that turns logging off, which the first
/// start imports into porter.db, because a first start with no log.config logs under /var/log.
/// </summary>
internal sealed class ConfigFolder : IDisposable
{
    public ConfigFolder()
    {
        Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "porterdns-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path);

        using FileStream stream = File.Create(System.IO.Path.Combine(Path, "log.config"));
        using BinaryWriter writer = new(stream);
        writer.Write("LS"u8);
        writer.Write((byte)2); // version
        writer.Write((byte)0); // logging type: none
        writer.Write((byte)4);
        writer.Write(Encoding.ASCII.GetBytes("logs"));
        writer.Write(false); // no stack trace
        writer.Write(0); // max log file days
        writer.Write(false); // use local time
    }

    public string Path { get; }

    public string PathOf(string name) => System.IO.Path.Combine(Path, name);

    public void Dispose()
    {
        try
        {
            Directory.Delete(Path, recursive: true);
        }
        catch (IOException)
        {
            // A timer in the code under test can still hold a file for a moment after disposal.
        }
    }
}
