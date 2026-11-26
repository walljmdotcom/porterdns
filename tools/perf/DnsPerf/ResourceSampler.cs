using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;

namespace DnsPerf;

/// <summary>CPU time used so far, resident memory, and thread count of a process at one moment.</summary>
internal readonly record struct ResourceSample(TimeSpan Wall, TimeSpan Cpu, long RssBytes, int Threads)
{
    public double RssMiB => RssBytes / (1024.0 * 1024.0);

    /// <summary>CPU used between two samples, as a percentage of one core.</summary>
    public static double CpuPercent(ResourceSample from, ResourceSample to)
    {
        double wall = (to.Wall - from.Wall).TotalSeconds;
        return wall <= 0 ? 0 : (to.Cpu - from.Cpu).TotalSeconds / wall * 100;
    }
}

/// <summary>
/// Reads a process's CPU time, RSS, and thread count: from /proc on Linux, and from <see cref="Process"/> elsewhere.
/// </summary>
internal sealed class ResourceSampler : IDisposable
{
    private readonly Process _process;
    private readonly string _statusPath;
    private readonly Stopwatch _clock = Stopwatch.StartNew();

    public ResourceSampler(int pid)
    {
        _process = Process.GetProcessById(pid);
        _statusPath = $"/proc/{pid}/status";
    }

    public bool HasExited => _process.HasExited;

    public ResourceSample Read()
    {
        _process.Refresh();
        TimeSpan cpu = _process.TotalProcessorTime;
        if (!OperatingSystem.IsLinux())
            return new ResourceSample(_clock.Elapsed, cpu, _process.WorkingSet64, _process.Threads.Count);

        long rss = 0;
        int threads = 0;

        foreach (string line in File.ReadLines(_statusPath))
        {
            if (line.StartsWith("VmRSS:", StringComparison.Ordinal))
                rss = long.Parse(line.AsSpan(6).Trim().TrimEnd("kB").Trim()) * 1024;
            else if (line.StartsWith("Threads:", StringComparison.Ordinal))
                threads = int.Parse(line.AsSpan(8).Trim());
        }

        return new ResourceSample(_clock.Elapsed, cpu, rss, threads);
    }

    public void Dispose() => _process.Dispose();
}

/// <summary>
/// Busy and total CPU time of the whole machine so far: from the first line of /proc/stat on Linux, and elsewhere
/// the summed CPU time of every running process (from ps) against wall time on every core, in milliseconds.
/// </summary>
internal readonly record struct MachineSample(long Busy, long Total)
{
    private static readonly Stopwatch Clock = Stopwatch.StartNew();

    public static MachineSample Read()
    {
        if (!OperatingSystem.IsLinux())
            return ReadFromPs();

        string line = File.ReadLines("/proc/stat").First();
        long total = 0;
        long idle = 0;
        int field = 0;
        foreach (Range part in line.AsSpan().Split(' '))
        {
            ReadOnlySpan<char> text = line.AsSpan()[part];
            if (text.IsEmpty || text.SequenceEqual("cpu"))
                continue;

            long ticks = long.Parse(text);
            total += ticks;

            // The fourth and fifth numbers are idle and waiting on I/O.
            if (field is 3 or 4)
                idle += ticks;

            field++;
        }

        return new MachineSample(total - idle, total);
    }

    /// <summary>CPU the whole machine used between two samples, as a percentage of one core.</summary>
    public static double CpuPercent(MachineSample from, MachineSample to)
    {
        long total = to.Total - from.Total;
        return total <= 0 ? 0 : (double)(to.Busy - from.Busy) / total * Environment.ProcessorCount * 100;
    }

    // ps prints cumulative CPU as [[dd-]hh:]mm:ss.ss. A process that exits between samples drops out, so this reads
    // low when short-lived processes ran.
    private static MachineSample ReadFromPs()
    {
        using Process ps = Process.Start(new ProcessStartInfo("ps", "-A -o time=") { RedirectStandardOutput = true })
            ?? throw new InvalidOperationException("ps did not start.");
        long busy = 0;
        string? line;
        while ((line = ps.StandardOutput.ReadLine()) is not null)
        {
            string[] parts = line.Trim().Replace('-', ':').Split(':');
            double seconds = 0;
            foreach (string part in parts)
                seconds = (seconds * 60) + double.Parse(part, CultureInfo.InvariantCulture);

            // A days field was turned into a fourth colon part, so it was multiplied by 60 where 24 was due.
            if (parts.Length == 4)
                seconds -= double.Parse(parts[0], CultureInfo.InvariantCulture) * (60 * 60 * 60 - 24 * 60 * 60);

            busy += (long)(seconds * 1000);
        }

        ps.WaitForExit();
        return new MachineSample(busy, (long)Clock.Elapsed.TotalMilliseconds * Environment.ProcessorCount);
    }
}
