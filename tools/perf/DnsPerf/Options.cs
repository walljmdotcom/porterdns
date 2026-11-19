using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;

namespace DnsPerf;

/// <summary>Command line options of the form <c>--name value</c>, plus bare <c>--flag</c> switches.</summary>
internal sealed class Options
{
    private readonly Dictionary<string, string?> _values = new(StringComparer.Ordinal);
    private readonly HashSet<string> _read = new(StringComparer.Ordinal);

    public Options(ReadOnlySpan<string> args)
    {
        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (!arg.StartsWith("--", StringComparison.Ordinal))
                throw new ArgumentException($"Unexpected argument '{arg}'.");

            string? value = (i + 1 < args.Length) && !args[i + 1].StartsWith("--", StringComparison.Ordinal)
                ? args[++i]
                : null;

            _values[arg[2..]] = value;
        }
    }

    public bool Flag(string name)
    {
        _read.Add(name);
        return _values.ContainsKey(name);
    }

    public string? String(string name)
    {
        _read.Add(name);
        return _values.TryGetValue(name, out string? value) ? value : null;
    }

    public string Required(string name) =>
        String(name) ?? throw new ArgumentException($"--{name} is required.");

    public int Int(string name, int fallback) =>
        String(name) is { } value ? int.Parse(value, CultureInfo.InvariantCulture) : fallback;

    public double Double(string name, double fallback) =>
        String(name) is { } value ? double.Parse(value, CultureInfo.InvariantCulture) : fallback;

    public TimeSpan Seconds(string name, double fallback) => TimeSpan.FromSeconds(Double(name, fallback));

    public IPEndPoint EndPoint(string name) => IPEndPoint.Parse(Required(name));

    /// <summary>Throws if an option was given that the command never asked for, which is most likely a typo.</summary>
    public void ThrowIfUnread()
    {
        foreach (string name in _values.Keys)
        {
            if (!_read.Contains(name))
                throw new ArgumentException($"Unknown option --{name}.");
        }
    }
}
