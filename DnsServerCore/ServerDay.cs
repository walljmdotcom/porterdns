#nullable enable

using System;
using System.Collections.Generic;

namespace DnsServerCore;

/// <summary>
/// The server's day: a date in the time zone of the server's clock, <see cref="TimeProvider.LocalTimeZone"/>, which
/// is the host's own zone. Every count of "today" runs from one of its midnights to the next, so a day is 23 or 25
/// hours long across a daylight-saving change.
/// </summary>
internal static class ServerDay
{
    /// <summary>The server's date at <paramref name="instant"/>.</summary>
    public static DateOnly DateOf(DateTimeOffset instant, TimeZoneInfo zone) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(instant, zone).DateTime);

    /// <summary>The server's date now.</summary>
    public static DateOnly Today(TimeProvider clock) => DateOf(clock.GetUtcNow(), clock.LocalTimeZone);

    /// <summary>
    /// When <paramref name="date"/> starts in <paramref name="zone"/>: its midnight. Where a clock change skips
    /// midnight, the day starts when the clock jumps past it, and where midnight comes twice, at the first.
    /// </summary>
    public static DateTimeOffset StartOf(DateOnly date, TimeZoneInfo zone)
    {
        DateTime midnight = date.ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified);

        if (zone.IsAmbiguousTime(midnight))
        {
            // The larger offset is the earlier of the two instants.
            TimeSpan first = TimeSpan.MinValue;
            foreach (TimeSpan offset in zone.GetAmbiguousTimeOffsets(midnight))
                first = offset > first ? offset : first;

            return new DateTimeOffset(midnight, first);
        }

        // In a skipped hour the offset from before the jump puts midnight at the instant of the jump.
        TimeSpan inForce = zone.IsInvalidTime(midnight)
            ? zone.GetUtcOffset(midnight.AddTicks(-1))
            : zone.GetUtcOffset(midnight);

        return new DateTimeOffset(midnight, inForce);
    }

    /// <summary>When the server's day holding <paramref name="instant"/> started.</summary>
    public static DateTimeOffset StartOf(DateTimeOffset instant, TimeZoneInfo zone) =>
        StartOf(DateOf(instant, zone), zone);

    /// <summary>When today started on the server's clock.</summary>
    public static DateTimeOffset TodayStart(TimeProvider clock) => StartOf(Today(clock), clock.LocalTimeZone);

    /// <summary>
    /// The span of the server's last <paramref name="days"/> days, today the last of them: from the first one's
    /// start to the midnight that ends today.
    /// </summary>
    public static (DateTimeOffset From, DateTimeOffset To) LastDays(int days, DateTimeOffset now, TimeZoneInfo zone)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(days, 1);

        DateOnly today = DateOf(now, zone);
        return (StartOf(today.AddDays(1 - days), zone), StartOf(today.AddDays(1), zone));
    }

    /// <summary>
    /// Where each day's bucket starts from <paramref name="from"/> to <paramref name="to"/>: at
    /// <paramref name="from"/>, then at each of the server's midnights after it and before <paramref name="to"/>.
    /// </summary>
    public static DateTimeOffset[] Starts(DateTimeOffset from, DateTimeOffset to, TimeZoneInfo zone)
    {
        List<DateTimeOffset> starts = [from];
        DateOnly date = DateOf(from, zone).AddDays(1);
        DateTimeOffset next = StartOf(date, zone);

        while (next < to)
        {
            starts.Add(next);
            date = date.AddDays(1);
            next = StartOf(date, zone);
        }

        return [.. starts];
    }
}
