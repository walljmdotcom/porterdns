#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using DnsServerCore.Data;
using DnsServerCore.History;
using Microsoft.Data.Sqlite;
using TechnitiumLibrary.IO;
using TechnitiumLibrary.Net;
using TechnitiumLibrary.Net.Dns;
using TechnitiumLibrary.Net.Dns.ResourceRecords;

namespace DnsServerCore.Statistics;

/// <summary>
/// Imports upstream's stat files into the 15-minute buckets the first time history.db is opened: each minute's counts
/// go into its bucket, and a day summary, kept only for a day no minute is left of, goes into the day's first bucket.
/// The web service's start moves the files aside, and they are never read again.
/// </summary>
/// <remarks>
/// A stat file that can't be read is logged and skipped, and the rest are imported. Upstream rewrote the current
/// hour's file every minute, so a power cut can leave one cut short, and that mustn't keep the DNS server from
/// starting.
/// </remarks>
internal static class StatFileImport
{
    private const string HourFileExtension = ".stat";
    private const string HourFileFormat = "yyyyMMddHH";
    private const string DayFileExtension = ".dstat";
    private const string DayFileFormat = "yyyyMMdd";
    private const long DayMilliseconds = 24 * 60 * 60 * 1000;

    /// <param name="configFolder">The folder whose stats/ folder holds the files.</param>
    public static async Task ImportOnceAsync(
        Database history,
        string configFolder,
        LogManager log,
        CancellationToken cancellationToken
    )
    {
        string folder = Path.Combine(configFolder, "stats");
        (int Hours, int Days)? imported = await history.RunAsync(
            (c, ct) => ImportOnceAsync(c, folder, log, ct),
            cancellationToken
        );

        if (imported is (int hours, int days))
        {
            log.Write(
                (hours + days) == 0
                    ? "Found no stat files to import. history.db holds the statistics from now on."
                    : "Imported " + hours + " hourly and " + days + " daily stat files from '" + folder
                        + "' into history.db. They are no longer read."
            );
        }
    }

    /// <returns>How many hourly and daily files were imported, or null when none were looked for.</returns>
    private static async Task<(int Hours, int Days)?> ImportOnceAsync(
        SqliteConnection connection,
        string folder,
        LogManager log,
        CancellationToken cancellationToken
    )
    {
        SqliteConnection c = connection;
        CancellationToken ct = cancellationToken;

        if ((await StatsCommands.SelectStatsImportAsync(c, ct).ToListAsync(ct)).Count > 0)
            return null;

        (Dictionary<long, StatCounts> buckets, int hours, int days) = Read(folder, log);

        await using SqliteTransaction transaction = connection.BeginTransaction();
        foreach ((long start, StatCounts n) in buckets.OrderBy(static bucket => bucket.Key))
        {
            await HistoryCommands.UpsertStatBucketAsync(
                c,
                DateTimeOffset.FromUnixTimeMilliseconds(start),
                "",
                n.Local,
                n.Cached,
                n.Resolved,
                n.Blocked,
                n.Dropped,
                n.NoError,
                n.NxDomain,
                n.ServerFailure,
                n.Refused,
                ct
            ).ExecuteAsync(ct);
        }

        await StatsCommands.InsertStatsImportAsync(c, DateTimeOffset.UtcNow, ct).ExecuteAsync(ct);
        await transaction.CommitAsync(ct);
        return (hours, days);
    }

    /// <summary>
    /// The counts of every stat file in the folder by bucket start, in Unix milliseconds, and how many hourly and
    /// daily files were read. Files of any other name are passed over.
    /// </summary>
    private static (Dictionary<long, StatCounts> Buckets, int Hours, int Days) Read(string folder, LogManager log)
    {
        Dictionary<long, StatCounts> buckets = [];
        HashSet<long> daysWithMinutes = [];
        List<(long Day, StatCounts Counts)> daySummaries = [];
        int hours = 0;
        int days = 0;

        string[] files = Directory.Exists(folder) ? Directory.GetFiles(folder) : [];
        foreach (string path in files.Order(StringComparer.Ordinal))
        {
            string name = Path.GetFileName(path);
            string stem = Path.GetFileNameWithoutExtension(name);
            string extension = Path.GetExtension(name);

            if ((extension == HourFileExtension) && TryParseFileTime(stem, HourFileFormat, out DateTime hour))
            {
                if (ReadFile(path, log, static reader => new HourlyStats(reader)) is not HourlyStats stats)
                    continue;

                for (int minute = 0; minute < 60; minute++)
                {
                    StatCounter counter = stats.MinuteStats[minute];
                    if (counter.HasNothing)
                        continue;

                    long at = new DateTimeOffset(hour.AddMinutes(minute)).ToUnixTimeMilliseconds();
                    long bucket = at - (at % (long)QueryHistory.BucketSpan.TotalMilliseconds);
                    buckets[bucket] = buckets.GetValueOrDefault(bucket) + counter.Counts;
                    daysWithMinutes.Add(at - (at % DayMilliseconds));
                }

                hours++;
            }
            else if ((extension == DayFileExtension) && TryParseFileTime(stem, DayFileFormat, out DateTime day))
            {
                if (ReadFile(path, log, static reader => new StatCounter(reader)) is not StatCounter counter)
                    continue;

                if (!counter.HasNothing)
                    daySummaries.Add((new DateTimeOffset(day).ToUnixTimeMilliseconds(), counter.Counts));

                days++;
            }
        }

        foreach ((long day, StatCounts counts) in daySummaries)
        {
            if (!daysWithMinutes.Contains(day))
                buckets[day] = buckets.GetValueOrDefault(day) + counts;
        }

        return (buckets, hours, days);
    }

    private static bool TryParseFileTime(string stem, string format, out DateTime time) =>
        DateTime.TryParseExact(
            stem,
            format,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
            out time
        );

    private static T? ReadFile<T>(string path, LogManager log, Func<BinaryReader, T> read)
        where T : class
    {
        try
        {
            using FileStream stream = new(path, FileMode.Open, FileAccess.Read);
            using BinaryReader reader = new(stream);
            return read(reader);
        }
        catch (Exception ex)
        {
            log.Write(
                "Could not read the stat file '" + Path.GetFileName(path) + "', so its statistics were not imported.",
                ex
            );
            return null;
        }
    }
}

/// <summary>
/// An hour of upstream's statistics as its .stat file holds them: 60 minute counters.
/// </summary>
internal sealed class HourlyStats
{
    public HourlyStats(BinaryReader bR)
    {
        if (Encoding.ASCII.GetString(bR.BaseStream.ReadExactly(2)) != "HS") //format
            throw new InvalidDataException("HourlyStats format is invalid.");

        byte version = bR.ReadByte();
        switch (version)
        {
            case 1:
                for (int i = 0; i < MinuteStats.Length; i++)
                    MinuteStats[i] = new StatCounter(bR);

                break;

            default:
                throw new InvalidDataException("HourlyStats version not supported.");
        }
    }

    public StatCounter[] MinuteStats { get; } = new StatCounter[60];
}

/// <summary>
/// One of upstream's stat counters, a minute's or a day's, as its stat files hold it. The counts are kept, and the
/// top lists after them are read past.
/// </summary>
internal sealed class StatCounter
{
    private readonly long _totalQueries;
    private readonly long _totalNoError;
    private readonly long _totalServerFailure;
    private readonly long _totalNxDomain;
    private readonly long _totalRefused;
    private readonly long _totalAuthoritative;
    private readonly long _totalRecursive;
    private readonly long _totalCached;
    private readonly long _totalBlocked;
    private readonly long _totalDropped;

    /// <summary>How many entries the top lists held, which upstream's own reader kept.</summary>
    private readonly long _listed;

    /// <remarks>
    /// Upstream's reader, step for step, so an upstream fix to it applies here. Where upstream filled its top
    /// lists, this reads each entry and drops it, as upstream itself does for the sections it no longer keeps.
    /// </remarks>
    public StatCounter(BinaryReader bR)
    {
        if (Encoding.ASCII.GetString(bR.BaseStream.ReadExactly(2)) != "SC") //format
            throw new InvalidDataException("StatCounter format is invalid.");

        byte version = bR.ReadByte();
        switch (version)
        {
            case 1:
            case 2:
            case 3:
            case 4:
            case 5:
            case 6:
                _totalQueries = bR.ReadInt32();
                _totalNoError = bR.ReadInt32();
                _totalServerFailure = bR.ReadInt32();
                _totalNxDomain = bR.ReadInt32();
                _totalRefused = bR.ReadInt32();

                if (version >= 3)
                {
                    _totalAuthoritative = bR.ReadInt32();
                    _totalRecursive = bR.ReadInt32();
                    _totalCached = bR.ReadInt32();
                    _totalBlocked = bR.ReadInt32();
                }
                else
                {
                    _totalBlocked = bR.ReadInt32();

                    if (version >= 2)
                        _totalCached = bR.ReadInt32();
                }

                if (version >= 6)
                    _ = bR.ReadInt32(); // clients

                {
                    int count = bR.ReadInt32(); // domains
                    _listed += count;

                    for (int i = 0; i < count; i++)
                    {
                        _ = bR.BaseStream.ReadShortString();
                        _ = bR.ReadInt32();
                    }
                }

                {
                    int count = bR.ReadInt32(); // blocked domains
                    _listed += count;

                    for (int i = 0; i < count; i++)
                    {
                        _ = bR.BaseStream.ReadShortString();
                        _ = bR.ReadInt32();
                    }
                }

                {
                    int count = bR.ReadInt32(); // query types
                    _listed += count;

                    for (int i = 0; i < count; i++)
                    {
                        _ = bR.ReadUInt16();
                        _ = bR.ReadInt32();
                    }
                }

                {
                    int count = bR.ReadInt32(); // clients
                    _listed += count;

                    for (int i = 0; i < count; i++)
                    {
                        _ = IPAddressExtensions.ReadFrom(bR);
                        _ = bR.ReadInt32();
                    }
                }

                if (version >= 4)
                {
                    int count = bR.ReadInt32();

                    for (int i = 0; i < count; i++)
                    {
                        _ = new DnsQuestionRecord(bR.BaseStream);
                        _ = bR.ReadInt32();
                    }
                }

                if (version >= 5)
                {
                    int count = bR.ReadInt32();

                    for (int i = 0; i < count; i++)
                    {
                        _ = IPAddressExtensions.ReadFrom(bR);
                        _ = bR.ReadInt32();
                    }
                }

                break;

            case 7:
            case 8:
            case 9:
            case 10:
                _totalQueries = bR.ReadInt64();
                _totalNoError = bR.ReadInt64();
                _totalServerFailure = bR.ReadInt64();
                _totalNxDomain = bR.ReadInt64();
                _totalRefused = bR.ReadInt64();

                _totalAuthoritative = bR.ReadInt64();
                _totalRecursive = bR.ReadInt64();
                _totalCached = bR.ReadInt64();
                _totalBlocked = bR.ReadInt64();

                if (version >= 8)
                    _totalDropped = bR.ReadInt64();

                _ = bR.ReadInt64(); // clients

                {
                    int count = bR.ReadInt32(); // domains
                    _listed += count;

                    for (int i = 0; i < count; i++)
                    {
                        _ = bR.BaseStream.ReadShortString();
                        _ = bR.ReadInt64();
                    }
                }

                {
                    int count = bR.ReadInt32(); // blocked domains
                    _listed += count;

                    for (int i = 0; i < count; i++)
                    {
                        _ = bR.BaseStream.ReadShortString();
                        _ = bR.ReadInt64();
                    }
                }

                {
                    int count = bR.ReadInt32(); // query types
                    _listed += count;

                    for (int i = 0; i < count; i++)
                    {
                        _ = bR.ReadUInt16();
                        _ = bR.ReadInt64();
                    }
                }

                if (version >= 8)
                {
                    int count = bR.ReadInt32(); // protocols
                    _listed += count;

                    for (int i = 0; i < count; i++)
                    {
                        _ = bR.ReadByte();
                        _ = bR.ReadInt64();
                    }
                }

                if (version >= 9)
                {
                    int count = bR.ReadInt32(); // clients, UDP and other
                    _listed += count;

                    for (int i = 0; i < count; i++)
                    {
                        _ = IPAddressExtensions.ReadFrom(bR);
                        _ = bR.ReadInt64();
                        _ = bR.ReadInt64();
                    }
                }
                else
                {
                    int count = bR.ReadInt32(); // clients
                    _listed += count;

                    for (int i = 0; i < count; i++)
                    {
                        _ = IPAddressExtensions.ReadFrom(bR);
                        _ = bR.ReadInt64();
                    }
                }

                if (version < 10)
                {
                    int count = bR.ReadInt32();

                    for (int i = 0; i < count; i++)
                    {
                        _ = new DnsQuestionRecord(bR.BaseStream);
                        _ = bR.ReadInt64();
                    }
                }

                if (version <= 8)
                {
                    int count = bR.ReadInt32();

                    for (int i = 0; i < count; i++)
                    {
                        _ = IPAddressExtensions.ReadFrom(bR);
                        _ = bR.ReadInt64();
                    }
                }

                break;

            default:
                throw new InvalidDataException("StatCounter version not supported.");
        }
    }

    /// <summary>True for a counter with no queries and nothing in its top lists, which upstream wrote for a quiet
    /// minute.</summary>
    public bool HasNothing => (_totalQueries == 0) && (_listed == 0);

    /// <summary>The counts as a bucket holds them: authoritative is local, and recursive is resolved.</summary>
    public StatCounts Counts =>
        new(
            _totalAuthoritative,
            _totalCached,
            _totalRecursive,
            _totalBlocked,
            _totalDropped,
            _totalNoError,
            _totalNxDomain,
            _totalServerFailure,
            _totalRefused
        );
}
