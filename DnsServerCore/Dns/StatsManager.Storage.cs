#nullable enable

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using DnsServerCore.Data;
using DnsServerCore.HttpApi.Models;
using DnsServerCore.Statistics;
using Microsoft.Data.Sqlite;
using TechnitiumLibrary.Net.Dns;
using TechnitiumLibrary.Net.Dns.ResourceRecords;

namespace DnsServerCore.Dns
{
    /// <summary>
    /// How the statistics reach history.db. The minutes of the last hour are counted in memory. Upkeep writes each
    /// minute once it's over, and charts over older spans read the minutes and day summaries back. A manager never
    /// opened on history.db, or one set to keep statistics in memory, writes and reads nothing.
    /// </summary>
    public sealed partial class StatsManager
    {
        private const string HourFileExtension = ".stat";
        private const string HourFileFormat = "yyyyMMddHH";
        private const string DayFileExtension = ".dstat";
        private const string DayFileFormat = "yyyyMMdd";

        // Upkeep writes a day's last minutes within this long of the day's end, so a summary made later has them all.
        private static readonly TimeSpan DaySummaryDelay = TimeSpan.FromMinutes(10);

        // Held by whatever reads or writes history.db or the caches over it, one at a time, so a chart never caches
        // an hour read just before upkeep added a minute to it.
        private readonly SemaphoreSlim _storeGate = new(1, 1);

        private Database? _database;

        /// <summary>
        /// How many queued updates the counters have taken in full, so a test can wait for the ones it queued.
        /// </summary>
        internal long CountedUpdates => Interlocked.Read(ref _countedUpdates);

        /// <summary>history.db, unless statistics are kept in memory only.</summary>
        private Database? Store => _enableInMemoryStats ? null : _database;

        /// <summary>
        /// Opens the statistics on history.db and loads the last hour's minutes from it. When history.db doesn't hold
        /// the statistics yet, imports upstream's stat files from the stats folder in one transaction. The web
        /// service's start moves the files aside, and they are never read again.
        /// </summary>
        /// <remarks>
        /// A stat file that can't be read is logged and skipped, and the rest are imported. Upstream rewrote the
        /// current hour's file every minute, so a power cut can leave one cut short, and that mustn't keep the DNS
        /// server from starting.
        /// </remarks>
        internal async Task OpenAsync(Database database, CancellationToken cancellationToken)
        {
            await _storeGate.WaitAsync(cancellationToken);
            try
            {
                (int Hours, int Days)? imported = await database.RunAsync(ImportOnceAsync, cancellationToken);
                if (imported is (int hours, int days))
                {
                    _dnsServer.LogManager.Write(
                        (hours + days) == 0
                            ? "StatsManager found no stat files to import. history.db holds the statistics from "
                                + "now on."
                            : "StatsManager imported " + hours + " hourly and " + days + " daily stat files from '"
                                + _statsFolder + "' into history.db. They are no longer read."
                    );
                }

                _database = database;
                await LoadLastHourStatsAsync();
            }
            finally
            {
                _storeGate.Release();
            }

            PrepareCounters(DateTime.UtcNow);
        }

        /// <summary>Imports the stat files unless history.db already holds the statistics.</summary>
        /// <returns>How many hourly and daily files were imported, or null when none were looked for.</returns>
        private async Task<(int Hours, int Days)?> ImportOnceAsync(
            SqliteConnection connection,
            CancellationToken cancellationToken
        )
        {
            List<DateTimeOffset> imported =
                await StatsCommands.SelectStatsImportAsync(connection, cancellationToken)
                    .ToListAsync(cancellationToken);

            if (imported.Count > 0)
                return null;

            await using SqliteTransaction transaction = connection.BeginTransaction();
            (int Hours, int Days) counts =
                await ImportStatFilesAsync(connection, StatFilesInFolder(), cancellationToken);
            await StatsCommands.InsertStatsImportAsync(connection, DateTimeOffset.UtcNow, cancellationToken)
                .ExecuteAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return counts;
        }

        /// <summary>Stops upkeep and writes the minutes that have ended. The minute still going is not kept.</summary>
        internal async Task StopAsync()
        {
            _maintenanceTimer.Dispose();
            _statsCleanupTimer.Dispose();
            _channelWriter.TryComplete();

            try
            {
                await MaintainAsync(DateTime.UtcNow);
            }
            catch (Exception ex)
            {
                _dnsServer.LogManager.Write(ex);
            }
        }

        /// <summary>
        /// Upkeep: makes the counters for the minutes ahead, closes each minute that has ended and writes it to
        /// history.db, sums yesterday into its summary, and drops what the caches no longer need.
        /// </summary>
        /// <param name="now">The time, which a test moves ahead to close a minute without waiting for it.</param>
        internal async Task MaintainAsync(DateTime now)
        {
            PrepareCounters(now);

            await _storeGate.WaitAsync();
            try
            {
                DateTime fiveMinutesAgo = now.AddMinutes(-5);
                for (int i = 0; i < 5; i++)
                {
                    DateTime minute = MinuteOf(fiveMinutesAgo.AddMinutes(i));

                    StatCounter? counter = _lastHourStatCounters[minute.Minute];
                    if ((counter is null) || counter.IsLocked)
                        continue;

                    counter.Lock();

                    if ((Store is Database database) && !counter.HasNothing)
                    {
                        try
                        {
                            await SavePeriodAsync(database, StatsCommands.MinuteSpan, minute, counter);
                            AddToCachedHour(minute, counter);
                        }
                        catch (SqliteException ex)
                        {
                            _dnsServer.LogManager.Write(
                                "StatsManager could not write the statistics of the minute "
                                + minute.ToString("u", CultureInfo.InvariantCulture) + " to history.db, so charts "
                                + "will miss it after a restart.",
                                ex
                            );
                        }
                    }

                    _lastHourStatCountersCopy[minute.Minute] = counter;
                }

                await LoadDailyStatsAsync(now.AddDays(-1));
                TrimCaches(now);
            }
            finally
            {
                _storeGate.Release();
            }
        }

        /// <summary>Deletes every statistic history.db holds and clears the charts.</summary>
        public async Task DeleteAllStatsAsync()
        {
            await _storeGate.WaitAsync();
            try
            {
                if (_database is Database database)
                {
                    await database.RunAsync(
                        static (c, ct) => StatsCommands.DeleteStatPeriodsAsync(c, ct).ExecuteAsync(ct),
                        CancellationToken.None
                    );
                }

                Flush();
            }
            finally
            {
                _storeGate.Release();
            }
        }

        /// <summary>
        /// The statistics as upstream's stat files, for a backup: one file per hour that has any, and one per day
        /// summary.
        /// </summary>
        internal async IAsyncEnumerable<(string Name, byte[] Bytes)> BackupStatFilesAsync(
            [EnumeratorCancellation] CancellationToken cancellationToken
        )
        {
            if (_database is not Database database)
                yield break;

            // Each file is read in work of its own, since the caller's own awaits run between them.
            List<DateTimeOffset> minutes = await database.RunAsync(
                static async (c, ct) =>
                    await StatsCommands.SelectStatPeriodStartsAsync(c, StatsCommands.MinuteSpan, ct).ToListAsync(ct),
                cancellationToken
            );

            foreach (DateTime hour in minutes.Select(static minute => HourOf(minute.UtcDateTime)).Distinct())
            {
                HourlyStats stats = new(
                    await database.RunAsync(
                        (c, ct) => ReadCountersAsync(c, StatsCommands.MinuteSpan, hour, hour.AddHours(1), ct),
                        cancellationToken
                    )
                );

                using MemoryStream mS = new();
                stats.WriteTo(new BinaryWriter(mS));
                yield return (FileName(hour, HourFileFormat, HourFileExtension), mS.ToArray());
            }

            List<DateTimeOffset> days = await database.RunAsync(
                static async (c, ct) =>
                    await StatsCommands.SelectStatPeriodStartsAsync(c, StatsCommands.DaySpan, ct).ToListAsync(ct),
                cancellationToken
            );

            foreach (DateTime day in days.Select(static day => day.UtcDateTime))
            {
                List<(DateTime StartsAt, StatCounter Counter)> stored = await database.RunAsync(
                    (c, ct) => ReadCountersAsync(c, StatsCommands.DaySpan, day, day.AddDays(1), ct),
                    cancellationToken
                );

                // Deleted since the list was read, by the days to keep.
                if (stored.Count == 0)
                    continue;

                using MemoryStream mS = new();
                stored[0].Counter.WriteTo(new BinaryWriter(mS));
                yield return (FileName(day, DayFileFormat, DayFileExtension), mS.ToArray());
            }
        }

        /// <summary>
        /// Puts the stat files of a backup into history.db in one transaction, replacing the minutes and days they
        /// hold, and loads the charts again. A file that can't be read is logged and skipped.
        /// </summary>
        /// <param name="files">Each file's name in the backup and a way to open it.</param>
        /// <param name="deleteExisting">Delete every statistic first, so only the backup's remain.</param>
        internal async Task RestoreStatsAsync(IEnumerable<(string Name, Func<Stream> Open)> files, bool deleteExisting)
        {
            await _storeGate.WaitAsync();
            try
            {
                if (_database is not Database database)
                    return;

                await database.RunAsync(
                    async (connection, ct) =>
                    {
                        await using SqliteTransaction transaction = connection.BeginTransaction();

                        if (deleteExisting)
                            await StatsCommands.DeleteStatPeriodsAsync(connection, ct).ExecuteAsync(ct);

                        await ImportStatFilesAsync(connection, files, ct);
                        await transaction.CommitAsync(ct);
                    },
                    CancellationToken.None
                );

                Flush();
                await LoadLastHourStatsAsync();
            }
            finally
            {
                _storeGate.Release();
            }
        }

        public Task<DashboardStats> GetLastDayHourWiseStatsAsync(bool utcFormat) =>
            WithStoreAsync(() => HourWiseStatsAsync(DateTime.UtcNow.AddHours(-24), 24, utcFormat));

        public Task<DashboardStats> GetLastWeekDayWiseStatsAsync(bool utcFormat) =>
            WithStoreAsync(() => DayWiseStatsAsync(DateTime.UtcNow.AddDays(-7).Date, 7, utcFormat));

        public Task<DashboardStats> GetLastMonthDayWiseStatsAsync(bool utcFormat) =>
            WithStoreAsync(() => DayWiseStatsAsync(DateTime.UtcNow.AddDays(-31).Date, 31, utcFormat));

        public Task<DashboardStats> GetLastYearMonthWiseStatsAsync(bool utcFormat) =>
            WithStoreAsync(() => LastYearMonthWiseStatsAsync(utcFormat));

        public Task<DashboardStats> GetMinuteWiseStatsAsync(DateTime startDate, DateTime endDate, bool utcFormat) =>
            WithStoreAsync(() => MinuteWiseStatsAsync(startDate, Count((endDate - startDate).TotalMinutes), utcFormat));

        public Task<DashboardStats> GetHourWiseStatsAsync(DateTime startDate, DateTime endDate, bool utcFormat) =>
            WithStoreAsync(() => HourWiseStatsAsync(startDate, Count((endDate - startDate).TotalHours), utcFormat));

        public Task<DashboardStats> GetDayWiseStatsAsync(DateTime startDate, DateTime endDate, bool utcFormat) =>
            WithStoreAsync(() => DayWiseStatsAsync(startDate, Count((endDate - startDate).TotalDays), utcFormat));

        public Task<DashboardStats> GetLastDayTopStatsAsync(DashboardTopStatsType type, int limit) =>
            WithStoreAsync(() => HourWiseTopStatsAsync(DateTime.UtcNow.AddHours(-24), 24, type, limit));

        public Task<DashboardStats> GetLastWeekTopStatsAsync(DashboardTopStatsType type, int limit) =>
            WithStoreAsync(() => DayWiseTopStatsAsync(DateTime.UtcNow.AddDays(-7).Date, 7, type, limit));

        public Task<DashboardStats> GetLastMonthTopStatsAsync(DashboardTopStatsType type, int limit) =>
            WithStoreAsync(() => DayWiseTopStatsAsync(DateTime.UtcNow.AddDays(-31).Date, 31, type, limit));

        public Task<DashboardStats> GetLastYearTopStatsAsync(DashboardTopStatsType type, int limit) =>
            WithStoreAsync(() => LastYearTopStatsAsync(type, limit));

        public Task<DashboardStats> GetMinuteWiseTopStatsAsync(
            DateTime startDate,
            DateTime endDate,
            DashboardTopStatsType type,
            int limit
        ) =>
            WithStoreAsync(
                () => MinuteWiseTopStatsAsync(startDate, Count((endDate - startDate).TotalMinutes), type, limit)
            );

        public Task<DashboardStats> GetHourWiseTopStatsAsync(
            DateTime startDate,
            DateTime endDate,
            DashboardTopStatsType type,
            int limit
        ) =>
            WithStoreAsync(
                () => HourWiseTopStatsAsync(startDate, Count((endDate - startDate).TotalHours), type, limit)
            );

        public Task<DashboardStats> GetDayWiseTopStatsAsync(
            DateTime startDate,
            DateTime endDate,
            DashboardTopStatsType type,
            int limit
        ) =>
            WithStoreAsync(() => DayWiseTopStatsAsync(startDate, Count((endDate - startDate).TotalDays), type, limit));

        /// <summary>The periods a span from its first to its last takes, both counted.</summary>
        private static int Count(double periodsBetween) => Convert.ToInt32(periodsBetween) + 1;

        private static DateTime MinuteOf(DateTime time) =>
            new(time.Year, time.Month, time.Day, time.Hour, time.Minute, 0, DateTimeKind.Utc);

        private static DateTime HourOf(DateTime time) =>
            new(time.Year, time.Month, time.Day, time.Hour, 0, 0, DateTimeKind.Utc);

        private static DateTime DayOf(DateTime time) =>
            new(time.Year, time.Month, time.Day, 0, 0, 0, DateTimeKind.Utc);

        private async Task<DashboardStats> WithStoreAsync(Func<Task<DashboardStats>> read)
        {
            await _storeGate.WaitAsync();
            try
            {
                return await read();
            }
            finally
            {
                _storeGate.Release();
            }
        }

        private void RunOnTimer(Func<Task> work) => _ = RunLoggedAsync(work);

        private async Task RunLoggedAsync(Func<Task> work)
        {
            try
            {
                await work();
            }
            catch (Exception ex)
            {
                _dnsServer.LogManager.Write(ex);
            }
        }

        /// <summary>
        /// Makes the counter of each of the next five minutes, where the minute has none or still has the closed one
        /// of an hour ago.
        /// </summary>
        private void PrepareCounters(DateTime now)
        {
            for (int i = 0; i < 5; i++)
            {
                int minute = now.AddMinutes(i).Minute;

                StatCounter? counter = _lastHourStatCounters[minute];
                if ((counter is null) || counter.IsLocked)
                    _lastHourStatCounters[minute] = new StatCounter();
            }
        }

        /// <summary>Deletes the minutes and day summaries older than the days to keep. A timer runs it hourly.
        /// </summary>
        internal async Task DeleteOldStatsAsync()
        {
            if (_maxStatFileDays < 1)
                return;

            DateTimeOffset cutoff = StoredTime.From(DateTime.UtcNow.AddDays(-_maxStatFileDays).Date);

            await _storeGate.WaitAsync();
            try
            {
                if (_database is not Database database)
                    return;

                await database.RunAsync(
                    async (c, ct) =>
                    {
                        foreach (long span in (long[])[StatsCommands.MinuteSpan, StatsCommands.DaySpan])
                            await StatsCommands.DeleteStatPeriodsBeforeAsync(c, span, cutoff, ct).ExecuteAsync(ct);
                    },
                    CancellationToken.None
                );
            }
            finally
            {
                _storeGate.Release();
            }
        }

        /// <summary>
        /// Reads the last hour's minutes from history.db for the last hour's chart. A minute being counted keeps its
        /// counter.
        /// </summary>
        private async Task LoadLastHourStatsAsync()
        {
            if (Store is not Database database)
                return;

            DateTime from = MinuteOf(DateTime.UtcNow.AddMinutes(-60));

            Dictionary<DateTime, StatCounter> stored = (await database.RunAsync(
                (c, ct) => ReadCountersAsync(c, StatsCommands.MinuteSpan, from, from.AddMinutes(60), ct),
                CancellationToken.None
            )).ToDictionary(static minute => minute.StartsAt, static minute => minute.Counter);

            for (int i = 0; i < 60; i++)
            {
                DateTime minute = from.AddMinutes(i);
                if (!stored.TryGetValue(minute, out StatCounter? counter))
                {
                    counter = new StatCounter();
                    counter.Lock();
                }

                StatCounter? counting = _lastHourStatCounters[minute.Minute];
                if ((counting is null) || counting.IsLocked)
                    _lastHourStatCounters[minute.Minute] = counter;

                _lastHourStatCountersCopy[minute.Minute] = counter;
            }
        }

        /// <summary>The hour's statistics, from the cache or history.db. The caller holds the store gate.</summary>
        /// <param name="forceReload">Read history.db even when the hour is cached.</param>
        /// <param name="ifNotExistsReturnEmptyHourlyStats">
        /// Answer the shared empty hour, which nothing can be added to, when history.db has none of the hour's minutes.
        /// </param>
        /// <param name="truncate">Keep only the top domains and clients, as charts need.</param>
        private async Task<HourlyStats> LoadHourlyStatsAsync(
            DateTime dateTime,
            bool forceReload = false,
            bool ifNotExistsReturnEmptyHourlyStats = false,
            bool truncate = true
        )
        {
            if (Store is not Database database)
                return HourlyStats.Empty;

            DateTime hour = HourOf(dateTime);

            if (
                !forceReload
                && _hourlyStatsCache.TryGetValue(hour, out HourlyStats? cached)
                && (!cached.Truncated || truncate)
                && !ReferenceEquals(cached, HourlyStats.Empty)
            )
            {
                return cached;
            }

            List<(DateTime StartsAt, StatCounter Counter)> minutes = await database.RunAsync(
                (c, ct) => ReadCountersAsync(c, StatsCommands.MinuteSpan, hour, hour.AddHours(1), ct),
                CancellationToken.None
            );

            HourlyStats hourlyStats;
            if (minutes.Count > 0)
            {
                hourlyStats = new HourlyStats(minutes);
                if (truncate)
                    hourlyStats.Truncate(STATS_TOP_LIMIT);
            }
            else
            {
                hourlyStats = ifNotExistsReturnEmptyHourlyStats ? HourlyStats.Empty : new HourlyStats();
            }

            _hourlyStatsCache[hour] = hourlyStats;
            return hourlyStats;
        }

        /// <summary>
        /// The day's summary, from the cache or history.db. A day with no summary is summed from its minutes, and the
        /// sum is kept as its summary once the day is over. The caller holds the store gate.
        /// </summary>
        private async Task<StatCounter> LoadDailyStatsAsync(DateTime dateTime)
        {
            if (Store is not Database database)
                return StatCounter.Empty;

            DateTime day = DayOf(dateTime);
            if (_dailyStatsCache.TryGetValue(day, out StatCounter? cached))
                return cached;

            (StatCounter dailyStats, bool final) = await database.RunAsync(
                (c, ct) => ReadDailyStatsAsync(c, day, ct),
                CancellationToken.None
            );

            if (final)
                _dailyStatsCache[day] = dailyStats;

            return dailyStats;
        }

        /// <summary>The day's summary, summed from its minutes and kept when it has none.</summary>
        /// <returns>The summary, and whether it is final, so it can be cached.</returns>
        private static async Task<(StatCounter Stats, bool Final)> ReadDailyStatsAsync(
            SqliteConnection connection,
            DateTime day,
            CancellationToken cancellationToken
        )
        {
            List<(DateTime StartsAt, StatCounter Counter)> stored = await ReadCountersAsync(
                connection,
                StatsCommands.DaySpan,
                day,
                day.AddDays(1),
                cancellationToken
            );

            StatCounter dailyStats;
            if (stored.Count > 0)
            {
                dailyStats = stored[0].Counter;
            }
            else
            {
                dailyStats = new StatCounter();
                dailyStats.Lock();

                List<(DateTime StartsAt, StatCounter Counter)> minutes = await ReadCountersAsync(
                    connection,
                    StatsCommands.MinuteSpan,
                    day,
                    day.AddDays(1),
                    cancellationToken
                );

                foreach ((DateTime _, StatCounter minute) in minutes)
                    dailyStats.Merge(minute);

                _ = dailyStats.Truncate(STATS_TOP_LIMIT);

                // A day still going, or one whose last minutes upkeep may not have written yet, is summed again next
                // time.
                if (day.AddDays(1) + DaySummaryDelay > DateTime.UtcNow)
                    return (dailyStats, false);

                if (!dailyStats.HasNothing)
                {
                    await using SqliteTransaction transaction = connection.BeginTransaction();
                    await dailyStats.WriteToAsync(connection, StatsCommands.DaySpan, day, cancellationToken);
                    await transaction.CommitAsync(cancellationToken);
                }
            }

            return (dailyStats, true);
        }

        private static Task SavePeriodAsync(
            Database database,
            long spanMinutes,
            DateTime startsAt,
            StatCounter counter
        ) =>
            database.RunAsync(
                async (connection, ct) =>
                {
                    await using SqliteTransaction transaction = connection.BeginTransaction();
                    await counter.WriteToAsync(connection, spanMinutes, startsAt, ct);
                    await transaction.CommitAsync(ct);
                },
                CancellationToken.None
            );

        /// <summary>
        /// Adds a minute just written to its hour in the cache, or drops the hour from the cache when it was cut to
        /// its top entries and can't take one.
        /// </summary>
        private void AddToCachedHour(DateTime minute, StatCounter counter)
        {
            DateTime hour = HourOf(minute);
            if (!_hourlyStatsCache.TryGetValue(hour, out HourlyStats? cached))
                return;

            if (ReferenceEquals(cached, HourlyStats.Empty) || cached.Truncated || (cached.MinuteStats is null))
                _hourlyStatsCache.TryRemove(hour, out _);
            else
                cached.UpdateStat(minute, counter);
        }

        /// <summary>
        /// Drops hours older than a day and days older than a year from the caches, and cuts the hours before the
        /// last one to their top entries without their minutes.
        /// </summary>
        private void TrimCaches(DateTime now)
        {
            DateTime oldestHour = HourOf(now.AddHours(-24));
            DateTime lastHour = HourOf(now.AddHours(-1));

            foreach (KeyValuePair<DateTime, HourlyStats> hour in _hourlyStatsCache)
            {
                if (hour.Key < oldestHour)
                {
                    _hourlyStatsCache.TryRemove(hour.Key, out _);
                }
                else if (hour.Key < lastHour)
                {
                    hour.Value.UnloadMinuteStats();
                    hour.Value.Truncate(STATS_TOP_LIMIT);
                }
            }

            DateTime aYearAgo = now.AddMonths(-12);
            DateTime oldestDay = new(aYearAgo.Year, aYearAgo.Month, 1, 0, 0, 0, DateTimeKind.Utc);

            foreach (KeyValuePair<DateTime, StatCounter> day in _dailyStatsCache)
            {
                if (day.Key < oldestDay)
                    _dailyStatsCache.TryRemove(day.Key, out _);
            }
        }

        /// <summary>The counters of the periods of that span that start in the range, oldest first.</summary>
        private static async Task<List<(DateTime StartsAt, StatCounter Counter)>> ReadCountersAsync(
            SqliteConnection connection,
            long spanMinutes,
            DateTime startsFrom,
            DateTime startsBefore,
            CancellationToken cancellationToken
        )
        {
            SqliteConnection c = connection;
            CancellationToken ct = cancellationToken;
            DateTimeOffset from = StoredTime.From(startsFrom);
            DateTimeOffset before = StoredTime.From(startsBefore);

            List<StatPeriodRow> periods =
                await StatsCommands.SelectStatPeriodsAsync(c, spanMinutes, from, before, ct).ToListAsync(ct);
            if (periods.Count == 0)
                return [];

            Dictionary<long, List<StatDomainRow>> domains = await RowGroups.ReadAsync(
                StatsCommands.SelectStatDomainsAsync(c, spanMinutes, from, before, ct),
                static row => row.PeriodId,
                ct
            );
            Dictionary<long, List<StatQueryTypeRow>> queryTypes = await RowGroups.ReadAsync(
                StatsCommands.SelectStatQueryTypesAsync(c, spanMinutes, from, before, ct),
                static row => row.PeriodId,
                ct
            );
            Dictionary<long, List<StatProtocolRow>> protocols = await RowGroups.ReadAsync(
                StatsCommands.SelectStatProtocolsAsync(c, spanMinutes, from, before, ct),
                static row => row.PeriodId,
                ct
            );
            Dictionary<long, List<StatClientRow>> clients = await RowGroups.ReadAsync(
                StatsCommands.SelectStatClientsAsync(c, spanMinutes, from, before, ct),
                static row => row.PeriodId,
                ct
            );

            List<(DateTime StartsAt, StatCounter Counter)> counters = new(periods.Count);
            foreach (StatPeriodRow period in periods)
            {
                counters.Add(
                    (
                        period.StartsAt.UtcDateTime,
                        new StatCounter(
                            period,
                            RowGroups.Of(domains, period.Id),
                            RowGroups.Of(queryTypes, period.Id),
                            RowGroups.Of(protocols, period.Id),
                            RowGroups.Of(clients, period.Id)
                        )
                    )
                );
            }

            return counters;
        }

        /// <summary>Upstream's stat files in the stats folder, in name order.</summary>
        private IEnumerable<(string Name, Func<Stream> Open)> StatFilesInFolder()
        {
            if (!Directory.Exists(_statsFolder))
                yield break;

            foreach (string file in Directory.GetFiles(_statsFolder).Order(StringComparer.Ordinal))
                yield return (Path.GetFileName(file), () => new FileStream(file, FileMode.Open, FileAccess.Read));
        }

        /// <summary>
        /// Writes each hourly file's minutes and each daily file's summary to history.db, replacing those already
        /// there. Files of any other name are passed over, and one that can't be read is logged and skipped. The
        /// caller's transaction covers the writes.
        /// </summary>
        /// <returns>How many hourly and daily files were written.</returns>
        private async Task<(int Hours, int Days)> ImportStatFilesAsync(
            SqliteConnection connection,
            IEnumerable<(string Name, Func<Stream> Open)> files,
            CancellationToken cancellationToken
        )
        {
            int hours = 0;
            int days = 0;

            foreach ((string name, Func<Stream> open) in files)
            {
                string stem = Path.GetFileNameWithoutExtension(name);
                string extension = Path.GetExtension(name);

                if ((extension == HourFileExtension) && TryParseFileTime(stem, HourFileFormat, out DateTime hour))
                {
                    if (ReadStatFile(name, open, static reader => new HourlyStats(reader)) is not HourlyStats stats)
                        continue;

                    for (int minute = 0; minute < 60; minute++)
                    {
                        StatCounter counter = stats.MinuteStats[minute];
                        if (!counter.HasNothing)
                        {
                            await counter.WriteToAsync(
                                connection,
                                StatsCommands.MinuteSpan,
                                hour.AddMinutes(minute),
                                cancellationToken
                            );
                        }
                    }

                    hours++;
                }
                else if ((extension == DayFileExtension) && TryParseFileTime(stem, DayFileFormat, out DateTime day))
                {
                    if (ReadStatFile(name, open, static reader => new StatCounter(reader)) is not StatCounter counter)
                        continue;

                    _ = counter.Truncate(STATS_TOP_LIMIT);
                    if (!counter.HasNothing)
                        await counter.WriteToAsync(connection, StatsCommands.DaySpan, day, cancellationToken);

                    days++;
                }
            }

            return (hours, days);
        }

        private static string FileName(DateTime time, string format, string extension) =>
            time.ToString(format, CultureInfo.InvariantCulture) + extension;

        private static bool TryParseFileTime(string stem, string format, out DateTime time) =>
            DateTime.TryParseExact(
                stem,
                format,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out time
            );

        private T? ReadStatFile<T>(string name, Func<Stream> open, Func<BinaryReader, T> read)
            where T : class
        {
            try
            {
                using Stream stream = open();
                using BinaryReader reader = new(stream);
                return read(reader);
            }
            catch (Exception ex)
            {
                _dnsServer.LogManager.Write(
                    "StatsManager could not read the stat file '" + name + "', so its statistics were not imported.",
                    ex
                );
                return null;
            }
        }

        partial class HourlyStats
        {
            /// <summary>An hour made of the minutes history.db holds for it. The rest are empty.</summary>
            public HourlyStats(List<(DateTime StartsAt, StatCounter Counter)> minutes)
                : this()
            {
                foreach ((DateTime startsAt, StatCounter counter) in minutes)
                {
                    _minuteStats[startsAt.Minute] = counter;
                    _hourStat.Merge(counter);
                }
            }
        }

        partial class StatCounter
        {
            /// <summary>A closed counter holding one period's rows.</summary>
            public StatCounter(
                StatPeriodRow period,
                List<StatDomainRow> domains,
                List<StatQueryTypeRow> queryTypes,
                List<StatProtocolRow> protocols,
                List<StatClientRow> clients
            )
            {
                _totalQueries = period.Queries;
                _totalNoError = period.NoError;
                _totalServerFailure = period.ServerFailure;
                _totalNxDomain = period.NxDomain;
                _totalRefused = period.Refused;

                _totalAuthoritative = period.Authoritative;
                _totalRecursive = period.Recursive;
                _totalCached = period.Cached;
                _totalBlocked = period.Blocked;
                _totalDropped = period.Dropped;

                _totalClients = period.Clients;

                _queryDomains = new ConcurrentDictionary<string, Counter>(1, domains.Count);
                _queryBlockedDomains = new ConcurrentDictionary<string, Counter>(1, 0);
                foreach (StatDomainRow domain in domains)
                {
                    ConcurrentDictionary<string, Counter> names = domain.Blocked ? _queryBlockedDomains : _queryDomains;
                    names.TryAdd(domain.Name, new Counter(domain.Hits));
                }

                _queryTypes = new ConcurrentDictionary<DnsResourceRecordType, Counter>(1, queryTypes.Count);
                foreach (StatQueryTypeRow queryType in queryTypes)
                {
                    _queryTypes.TryAdd(
                        (DnsResourceRecordType)checked((ushort)queryType.Type),
                        new Counter(queryType.Hits)
                    );
                }

                _protocolTypes = new ConcurrentDictionary<DnsTransportProtocol, Counter>(1, protocols.Count);
                foreach (StatProtocolRow protocol in protocols)
                {
                    _protocolTypes.TryAdd(
                        (DnsTransportProtocol)checked((byte)protocol.Protocol),
                        new Counter(protocol.Hits)
                    );
                }

                _clientIpAddressesUdpTcp = new ConcurrentDictionary<IPAddress, (Counter, Counter)>(
                    1,
                    clients.Count
                );
                foreach (StatClientRow client in clients)
                {
                    _clientIpAddressesUdpTcp.TryAdd(
                        client.Address,
                        (new Counter(client.UdpHits), new Counter(client.OtherHits))
                    );
                }

                _locked = true;
            }

            /// <summary>True when the period saw no query, so there is nothing to keep.</summary>
            public bool HasNothing =>
                (_totalQueries == 0)
                && _queryDomains.IsEmpty
                && _queryBlockedDomains.IsEmpty
                && _queryTypes.IsEmpty
                && _protocolTypes.IsEmpty
                && _clientIpAddressesUdpTcp.IsEmpty;

            /// <summary>
            /// Writes the counter as the period of that span and start, in place of any already there. The caller's
            /// transaction covers the writes.
            /// </summary>
            public async Task WriteToAsync(
                SqliteConnection connection,
                long spanMinutes,
                DateTime startsAt,
                CancellationToken cancellationToken
            )
            {
                SqliteConnection c = connection;
                CancellationToken ct = cancellationToken;
                DateTimeOffset at = StoredTime.From(startsAt);

                await StatsCommands.DeleteStatPeriodAsync(c, spanMinutes, at, ct).ExecuteAsync(ct);

                long id = await StatsCommands.InsertStatPeriodAsync(
                    c,
                    spanMinutes,
                    at,
                    _totalQueries,
                    _totalNoError,
                    _totalServerFailure,
                    _totalNxDomain,
                    _totalRefused,
                    _totalAuthoritative,
                    _totalRecursive,
                    _totalCached,
                    _totalBlocked,
                    _totalDropped,
                    _totalClients,
                    ct
                ).SingleAsync(ct);

                foreach (KeyValuePair<string, Counter> domain in _queryDomains)
                {
                    await StatsCommands.InsertStatDomainAsync(c, id, false, domain.Key, domain.Value.Count, ct)
                        .ExecuteAsync(ct);
                }

                foreach (KeyValuePair<string, Counter> domain in _queryBlockedDomains)
                {
                    await StatsCommands.InsertStatDomainAsync(c, id, true, domain.Key, domain.Value.Count, ct)
                        .ExecuteAsync(ct);
                }

                foreach (KeyValuePair<DnsResourceRecordType, Counter> queryType in _queryTypes)
                {
                    await StatsCommands.InsertStatQueryTypeAsync(c, id, (long)queryType.Key, queryType.Value.Count, ct)
                        .ExecuteAsync(ct);
                }

                foreach (KeyValuePair<DnsTransportProtocol, Counter> protocol in _protocolTypes)
                {
                    await StatsCommands.InsertStatProtocolAsync(c, id, (long)protocol.Key, protocol.Value.Count, ct)
                        .ExecuteAsync(ct);
                }

                foreach (KeyValuePair<IPAddress, (Counter, Counter)> client in _clientIpAddressesUdpTcp)
                {
                    await StatsCommands.InsertStatClientAsync(
                        c,
                        id,
                        client.Key,
                        client.Value.Item1.Count,
                        client.Value.Item2.Count,
                        ct
                    ).ExecuteAsync(ct);
                }
            }
        }
    }
}
