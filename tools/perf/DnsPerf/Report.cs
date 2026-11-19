using System;
using System.Collections.Generic;
using System.Globalization;
using TechnitiumLibrary.Net.Dns;

namespace DnsPerf;

internal static class Report
{
    public static void Load(LoadOptions options, LoadResult result)
    {
        double seconds = result.SendTime.TotalSeconds;
        List<string> codes = [];
        for (int code = 0; code < result.ResponseCodes.Length; code++)
        {
            if (result.ResponseCodes[code] > 0)
                codes.Add($"{(DnsResponseCode)code}={result.ResponseCodes[code]}");
        }

        Line($"load: target {options.QueriesPerSecond}/s for {options.Duration.TotalSeconds:0} s");
        Line($"  hit ratio {options.HitRatio:0.00} over {options.HotNames} names");
        Line($"  sent {result.Sent} ({result.Sent / seconds:0.0}/s)");
        Line($"  answered {result.Answered} ({result.Answered / seconds:0.0}/s), timed out {result.TimedOut}");
        Line($"  answers {string.Join(' ', codes)}");
        Line($"  latency ms p50 {result.Percentile(0.50):0.00} p90 {result.Percentile(0.90):0.00}");
        Line($"  latency ms p99 {result.Percentile(0.99):0.00} max {result.Percentile(1):0.00}");
    }

    public static void SampleLine(ResourceSample previous, ResourceSample current)
    {
        double cpu = ResourceSample.CpuPercent(previous, current);
        Line($"{current.Wall.TotalSeconds:0.0},{cpu:0.0},{current.RssMiB:0.0},{current.Threads}");
    }

    public static void Line(FormattableString text) => Console.WriteLine(text.ToString(CultureInfo.InvariantCulture));
}
