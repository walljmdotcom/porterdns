using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using DnsServerCore.HttpApi.Models;

namespace DnsServerCore.Tests.Statistics;

/// <summary>Reads the charts and top lists a statistics query answers, as values a test can compare.</summary>
internal static class StatsCharts
{
    /// <summary>A time as the charts label it when asked for UTC.</summary>
    public static string Iso(DateTime time) => time.ToString("O", CultureInfo.InvariantCulture);

    /// <summary>The main chart's label for each bucket.</summary>
    public static string[] Labels(DashboardStats stats) => MainChart(stats).Labels;

    /// <summary>The main chart's value in each bucket for one line, such as "Total" or "Cached".</summary>
    public static long[] Of(DashboardStats stats, string line) =>
        MainChart(stats).DataSets.Single(set => set.Label == line).Data;

    /// <summary>The queries in each bucket of the main chart.</summary>
    public static long[] Total(DashboardStats stats) => Of(stats, "Total");

    /// <summary>A top list as "name=hits", in the order answered.</summary>
    public static string[] Top(IEnumerable<DashboardStats.TopStats>? top) =>
        [.. (top ?? []).Select(static item => item.Name + "=" + item.Hits.ToString(CultureInfo.InvariantCulture))];

    /// <summary>A one-line chart as "label=value", in the order answered.</summary>
    public static string[] Pairs(DashboardStats.ChartData? chart)
    {
        DashboardStats.ChartData data = chart ?? throw new InvalidOperationException("The answer has no such chart.");
        return
        [
            .. data.Labels.Zip(
                data.DataSets[0].Data,
                static (label, hits) => label + "=" + hits.ToString(CultureInfo.InvariantCulture)
            ),
        ];
    }

    private static DashboardStats.ChartData MainChart(DashboardStats stats) =>
        stats.MainChartData ?? throw new InvalidOperationException("The answer has no main chart.");
}
