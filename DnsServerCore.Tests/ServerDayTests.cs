using System;
using System.Globalization;
using Xunit;

namespace DnsServerCore.Tests;

/// <summary>
/// The server's day: where each date starts in the server's zone, on ordinary days, on the 23- and 25-hour days a
/// daylight-saving change makes, where a change skips or repeats midnight, and in a zone a quarter hour off UTC.
/// </summary>
public sealed class ServerDayTests
{
    [Theory]
    [InlineData("Eastern", "2026-01-15", "2026-01-15T05:00:00Z", 24)]
    [InlineData("Eastern", "2026-03-07", "2026-03-07T05:00:00Z", 24)]
    [InlineData("Eastern", "2026-03-08", "2026-03-08T05:00:00Z", 23)]
    [InlineData("Eastern", "2026-03-09", "2026-03-09T04:00:00Z", 24)]
    [InlineData("Eastern", "2026-07-04", "2026-07-04T04:00:00Z", 24)]
    [InlineData("Eastern", "2026-10-31", "2026-10-31T04:00:00Z", 24)]
    [InlineData("Eastern", "2026-11-01", "2026-11-01T04:00:00Z", 25)]
    [InlineData("Eastern", "2026-11-02", "2026-11-02T05:00:00Z", 24)]
    [InlineData("MidnightShift", "2026-03-07", "2026-03-07T03:00:00Z", 24)]
    [InlineData("MidnightShift", "2026-03-08", "2026-03-08T03:00:00Z", 23)]
    [InlineData("MidnightShift", "2026-10-31", "2026-10-31T02:00:00Z", 24)]
    [InlineData("MidnightShift", "2026-11-01", "2026-11-01T02:00:00Z", 25)]
    [InlineData("QuarterHour", "2026-03-08", "2026-03-07T18:15:00Z", 24)]
    public void EachDate_StartsAtTheServersMidnight_AndRunsToTheNext(
        string zoneName,
        string dateText,
        string startText,
        int hours
    )
    {
        TimeZoneInfo zone = TestZones.Named(zoneName);
        DateOnly date = DateOnly.ParseExact(dateText, "yyyy-MM-dd", CultureInfo.InvariantCulture);
        DateTimeOffset start = DateTimeOffset.Parse(startText, CultureInfo.InvariantCulture);

        Assert.Equal(start, ServerDay.StartOf(date, zone));
        Assert.Equal(TimeSpan.FromHours(hours), ServerDay.StartOf(date.AddDays(1), zone) - start);

        // A query a moment either side of midnight lands in the day it was asked in.
        Assert.Equal(date.AddDays(-1), ServerDay.DateOf(start.AddTicks(-1), zone));
        Assert.Equal(date.AddDays(-1), ServerDay.DateOf(start.AddMinutes(-1), zone));
        Assert.Equal(date, ServerDay.DateOf(start, zone));
        Assert.Equal(date, ServerDay.DateOf(start.AddMinutes(1), zone));
        Assert.Equal(start, ServerDay.StartOf(start.AddHours(hours).AddTicks(-1), zone));
    }

    /// <summary>The day comes from the zone, not from UTC's date or the host's zone.</summary>
    [Fact]
    public void TheServersDate_IsTheZones_NotUtcs()
    {
        DateTimeOffset lateEvening = new(2026, 1, 16, 3, 0, 0, TimeSpan.Zero);

        Assert.Equal(new DateOnly(2026, 1, 15), ServerDay.DateOf(lateEvening, TestZones.Eastern));
        Assert.Equal(new DateOnly(2026, 1, 16), ServerDay.DateOf(lateEvening, TimeZoneInfo.Utc));
        Assert.Equal(new DateOnly(2026, 1, 16), ServerDay.DateOf(lateEvening, TestZones.QuarterHour));
    }

    [Theory]
    // A minute before and after the server's midnight, the day after the clocks went forward.
    [InlineData("2026-03-10T03:59:00Z", 3, "2026-03-07T05:00:00Z", "2026-03-10T04:00:00Z")]
    [InlineData("2026-03-10T04:01:00Z", 3, "2026-03-08T05:00:00Z", "2026-03-11T04:00:00Z")]
    // Today alone, on the 25-hour day the clocks go back, early and late.
    [InlineData("2026-11-01T04:30:00Z", 1, "2026-11-01T04:00:00Z", "2026-11-02T05:00:00Z")]
    [InlineData("2026-11-02T04:59:00Z", 1, "2026-11-01T04:00:00Z", "2026-11-02T05:00:00Z")]
    [InlineData("2026-11-02T05:00:00Z", 1, "2026-11-02T05:00:00Z", "2026-11-03T05:00:00Z")]
    // A year back crosses both changes.
    [InlineData("2026-11-25T17:00:00Z", 365, "2025-11-26T05:00:00Z", "2026-11-26T05:00:00Z")]
    public void TheLastDays_RunFromAServerMidnight_ToTheOneThatEndsToday(
        string nowText,
        int days,
        string fromText,
        string toText
    )
    {
        (DateTimeOffset from, DateTimeOffset to) = ServerDay.LastDays(
            days,
            DateTimeOffset.Parse(nowText, CultureInfo.InvariantCulture),
            TestZones.Eastern
        );

        Assert.Equal(DateTimeOffset.Parse(fromText, CultureInfo.InvariantCulture), from);
        Assert.Equal(DateTimeOffset.Parse(toText, CultureInfo.InvariantCulture), to);
    }

    [Fact]
    public void TheLastDays_NeedAtLeastOne()
    {
        Assert.Throws<ArgumentOutOfRangeException>(
            () => ServerDay.LastDays(0, DateTimeOffset.UtcNow, TestZones.Eastern)
        );
    }

    public static TheoryData<string, string, string[]> DaySpans { get; } = new()
    {
        // Whole days across the change to daylight time: 24, 23, and 24 hours.
        {
            "2026-03-07T05:00:00Z",
            "2026-03-10T04:00:00Z",
            ["2026-03-07T05:00:00Z", "2026-03-08T05:00:00Z", "2026-03-09T04:00:00Z"]
        },
        // A span that starts mid-day starts its first bucket there.
        {
            "2026-03-07T12:00:00Z",
            "2026-03-10T04:00:00Z",
            ["2026-03-07T12:00:00Z", "2026-03-08T05:00:00Z", "2026-03-09T04:00:00Z"]
        },
        // A span that ends mid-day still gets that day's bucket.
        { "2026-10-31T04:00:00Z", "2026-11-02T01:00:00Z", ["2026-10-31T04:00:00Z", "2026-11-01T04:00:00Z"] },
        // A span inside one day is one bucket.
        { "2026-11-01T06:00:00Z", "2026-11-01T07:00:00Z", ["2026-11-01T06:00:00Z"] },
    };

    [Theory]
    [MemberData(nameof(DaySpans))]
    public void DayBuckets_StartAtFrom_ThenAtEachServerMidnight(string fromText, string toText, string[] expected)
    {
        DateTimeOffset[] starts = ServerDay.Starts(
            DateTimeOffset.Parse(fromText, CultureInfo.InvariantCulture),
            DateTimeOffset.Parse(toText, CultureInfo.InvariantCulture),
            TestZones.Eastern
        );

        Assert.Equal(
            Array.ConvertAll(expected, static s => DateTimeOffset.Parse(s, CultureInfo.InvariantCulture)),
            starts
        );
    }
}
