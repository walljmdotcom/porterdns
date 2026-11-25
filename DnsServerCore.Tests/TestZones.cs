using System;

namespace DnsServerCore.Tests;

/// <summary>
/// Time zones made in code, so a test of the server's day gets the same answer on any host, whatever its own zone
/// and time zone database.
/// </summary>
internal static class TestZones
{
    /// <summary>
    /// UTC-5, and UTC-4 from 02:00 on the second Sunday of March to 02:00 on the first Sunday of November, as New
    /// York keeps. In 2026 the clocks change on March 8 and November 1.
    /// </summary>
    public static TimeZoneInfo Eastern { get; } = WithDaylight(
        "Test/Eastern",
        TimeSpan.FromHours(-5),
        new DateTime(1, 1, 1, 2, 0, 0),
        new DateTime(1, 1, 1, 2, 0, 0)
    );

    /// <summary>
    /// UTC-3, with daylight time that starts by skipping midnight and ends by going back from 01:00 to midnight, on
    /// the same Sundays as <see cref="Eastern"/>. In 2026, March 8 has no midnight and November 1 has two.
    /// </summary>
    public static TimeZoneInfo MidnightShift { get; } = WithDaylight(
        "Test/MidnightShift",
        TimeSpan.FromHours(-3),
        new DateTime(1, 1, 1, 0, 0, 0),
        new DateTime(1, 1, 1, 1, 0, 0)
    );

    /// <summary>UTC+5:45 all year, as Nepal keeps: midnight falls a quarter past an hour in UTC.</summary>
    public static TimeZoneInfo QuarterHour { get; } = TimeZoneInfo.CreateCustomTimeZone(
        "Test/QuarterHour",
        new TimeSpan(5, 45, 0),
        "Test QuarterHour",
        "Test QuarterHour"
    );

    public static TimeZoneInfo Named(string name) =>
        name switch
        {
            nameof(Eastern) => Eastern,
            nameof(MidnightShift) => MidnightShift,
            nameof(QuarterHour) => QuarterHour,
            _ => throw new ArgumentOutOfRangeException(nameof(name), name, "No such test zone."),
        };

    private static TimeZoneInfo WithDaylight(string id, TimeSpan baseOffset, DateTime springAt, DateTime fallAt)
    {
        TimeZoneInfo.AdjustmentRule rule = TimeZoneInfo.AdjustmentRule.CreateAdjustmentRule(
            DateTime.MinValue.Date,
            DateTime.MaxValue.Date,
            TimeSpan.FromHours(1),
            TimeZoneInfo.TransitionTime.CreateFloatingDateRule(springAt, 3, 2, DayOfWeek.Sunday),
            TimeZoneInfo.TransitionTime.CreateFloatingDateRule(fallAt, 11, 1, DayOfWeek.Sunday)
        );

        return TimeZoneInfo.CreateCustomTimeZone(id, baseOffset, id, id, id + " daylight", [rule]);
    }
}
