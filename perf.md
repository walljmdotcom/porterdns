# Performance tracking

Where PorterDNS spends time and memory, measured before and after each fix. The engine's earlier work (resolver pool, thread spin, cache limit, per-query allocations) is in [tools/perf/baseline.md](tools/perf/baseline.md), on different hardware, so don't compare its numbers with these.

## Contents

- [Bottlenecks](#bottlenecks)
- [DNS query path](#dns-query-path)
- [Query history API](#query-history-api)
- [Thread pool starvation](#thread-pool-starvation)
- [Core blocking](#core-blocking)
- [Not measured yet](#not-measured-yet)
- [How to repeat](#how-to-repeat)

## Bottlenecks

Ranked by what a user of a home server would notice. "Before" is e315f9d4; "After" is the `perf-history` branch. History API numbers are medians on the seeded month described under [Query history API](#query-history-api).

| # | Subsystem | Function or query | Metric | Before | After | Delta |
|---|---|---|---|---|---|---|
| 1 | History API | `SelectTopDomains.sql` via `QueryHistory.TopDomainsAsync` (Overview, 30 d, top domains) | ms | 2,753 | 847 | −69% |
| 2a | History API | `SelectQueryCounts.sql` via `QueryHistory.CountsAsync` (Queries page, every load), no filter | ms | 1,315 | 15.9 | −98.8% |
| 2b | History API | same, result filter (counts leave it out) | ms | 1,329 | 15.7 | −98.8% |
| 2c | History API | same, device | ms | 526 | 9.6 | −98.2% |
| 2d | History API | same, domain | ms | 500 | 8.1 | −98.4% |
| 2e | History API | same, last day | ms | 39.0 | 2.3 | −94% |
| 3 | History API | `SelectTopBlockedDomains.sql` (Overview top blocked) 24 h / 7 d / 30 d / 1 y | ms | 23 / 155 / 679 / 715 | 16 / 79 / 307 / 309 | −30% / −49% / −55% / −57% |
| 4 | History API | `SelectStatBuckets.sql` (Overview, 1 y chart) | ms | 668 | 624 | not changed |
| 5 | History recording | `QueryHistory.FlushAsync` per row: generated `InsertQueryAsync`, plus `UpsertDomainDayAsync` after the rollup | bytes / µs per row, every row a new name | 5,617 / 14 | 8,300 / 23 | +48% / +62% (rollup's cost, before command reuse) |
| 6 | History recording | `QueryHistory.AnswerJson`, one A record (three) | bytes per query | 592 (816) | 120 (296) | −80% (−64%) |
| 7 | History recording | rest of `QueryHistory.Record` (address string, two `with` copies of the row) | bytes per query | 498 | 282 | −43% |
| 8 | Core blocking | `BlockingManager` snapshot of a 1,000,000-domain list | MB of live heap for the list (gcdump) | 104 | 34 | −67% |
| 8b | Core blocking | refresh of that list under load (`DnsPerf --refresh-at`): queries sent while it is read | p99 ms | 12.8 | 1.7 | −86% |
| 8c | Core blocking | same, the server's peak RSS during the load | MiB | 566 | 421 | −26% |
| 9 | History storage | `history.db` for 30 days at 150,000 queries a day | MB on disk | 969 | | |
| 10 | DNS query path | old `StatsManager` counting every query beside `QueryHistory`, 90% misses, history on (off) | bytes per query | 22,353 (13,958) | 21,846 (13,493) | −2.3% (−3.3%) |

Fixes on `perf-history`:

- 2: counts filtered by time and device alone sum the whole 15-minute buckets and count rows only in the part-buckets at the ends; device and domain counts have their own statements, so they use their indexes. Committed as 35b7fa0f.
- 1 and 3: `domain_days`, a daily sum per UTC day and name written with the rows at flush; a top list reads whole days from it and rows for the part-days at either end. Without a device it reads the sums; with one it reads rows through the device index. Not committed: see the open issue below.

Fixes on main, measured as described under [Allocation probe](#allocation-probe) (6 and 7) and [Before and after on one machine](#before-and-after-on-one-machine) (10); their before figures were taken at the commit before each fix rather than at e315f9d4 (7c807cd7 for 6, 79167382 for 7, 8a5dab10 for 8, 90daed59 for 10):

- 6: the recording thread keeps one buffer and one `Utf8JsonWriter` and resets them for each answer, and `ApiDns.TypeName` reads the type's name with `Enum.GetName` instead of `ToString`, which boxed the enum (24 B a record). What is left is the answer's own string. The stored JSON is byte for byte what a new writer makes, which `EachAnswer_IsWrittenWhole_WhateverWasWrittenBeforeIt` checks. `Record` as a whole went from 1,090 to 618 bytes a query.
- 7: `Record` takes the row's id before it describes the query, so the row and its pending entry are made once with the id in them instead of copied with `with` to set it. Ids come from `Interlocked.Increment`, outside the lock; the answered-query thread is the only caller, so rows still reach the pending list in id order. `Record` as a whole went from 618 to 402 bytes a query (−35%). What is left is the row, its pending entry, the client's address as text, and the pending list's growth. The before figure, 498, is `Record` less `AnswerJson` at 79167382; the 450 measured earlier used another method.
- 8: `DomainSet` keeps its names as ASCII bytes, a length byte each, in one array, with an open-addressing table of `long` slots that each hold a name's hash and its offset, instead of a `HashSet<string>` with a string per name. Hashes are `string.GetHashCode` of the span, randomized per process, so a list can't be made to collide. Its interface didn't change. A miss still allocates nothing; a match now makes the matched entry's string from the name asked, where it used to hand back the stored one. Live heap with the list went from 104.7 MB (1.22 million objects) to 45.8 MB (0.22 million). The list's share is 34 MB: 22.9 MB of text and 11.4 MB of slots. A refresh under load no longer shows: the queries sent while it is read went from p99 12.8 ms to 1.7 ms, and the peak RSS from 566 to 421 MiB. Idle RSS fell less, 347 to 318 MiB, since most of it is heap the runtime keeps after reading the list rather than the list itself; see [Core blocking](#core-blocking).
- 10: every query is counted once, by `QueryHistory.Record`, which fills the 15-minute buckets and keeps the totals since start the Prometheus metrics write. `StatsManager`, its per-minute tables in `history.db`, and `DnsServerCore.HttpApi` are deleted. The thread that hands each finished query on (`Dns/AnsweredQueryQueue.cs`) and the per-client counts the rate limit samples (`Dns/ClientQueryRates.cs`) moved out of it, and upstream's stat files import straight into the buckets. The saving is small: about 500 bytes a miss and 120 a cache hit, and 5 to 8 MiB less RSS under miss-heavy load. CPU and latency don't move beyond run-to-run spread. The table under [Before and after on one machine](#before-and-after-on-one-machine) has every case.

Resolved on the branch, uncommitted: with database work on threads of its own, the full suite passed 1,946 of 1,946 in 53 s on 2026-11-26. Before that, with the rollup change, the full test run failed `RateLimitTests.OverTheLimit_WithNoTruncation_IsDropped` (and once `SecondaryZoneTests.NotifyForAZoneThatIsNotSecondary_IsRefused`): thread pool starvation, described under [Thread pool starvation](#thread-pool-starvation). The rollup adds a little more blocking SQLite work at the start of a run and tips a suite that was already at the edge; which part of it does that isn't pinned down.

The first baseline, taken at 8f703649, had a seed bug: SQLite drew a new `random()` for each reference to a flattened subquery's column, so nearly every row had its own name and a reversed name that didn't match it. That inflated every name-grouping number, top domains most (3,135 ms). The table above uses the corrected seed.

Why each is slow:

1. Groups every query row in the range by name, then sorts: two temporary B-trees over 4.5 million rows (`EXPLAIN QUERY PLAN`). After the rollup it groups the day sums instead, still with a temporary B-tree, so its cost follows how many distinct names a day sees.
2. Optional filters written as `($deviceId IS NULL OR device_id = $deviceId)` stop SQLite using `queries_device` or `queries_reversed_name`, so every filter scans the whole id range. With no filter it counts all 30 days on each Queries page load. The row list beside it uses one statement per filter and takes 2 to 5 ms.
3. Same as 1, over the blocked rows.
4. Sums 1.4 million 15-minute buckets (365 days × 96 × 40 devices) by start.
5. A new `SqliteCommand` with 18 parameters, prepared again, for every row of every flush. This is 85% of what recording a query allocates.
6. An `ArrayBufferWriter`, a `Utf8JsonWriter`, and the record text per answered query.
7. `RemoteEP.Address.ToString()`, and `pending with { Row = pending.Row with { Id = ... } }` copying both records to set the id.
8. About 218 bytes per domain. Load allocates about 280 MB and the heap peaks at 295 MB before settling at 195 MB. A gcdump with the list held showed 104.7 MB live: a 22.3 MB `HashSet` entry array, 5.6 MB of buckets, and about 77 MB in 1.02 million strings, about 75 bytes each for a 22-character name.
9. About 215 bytes per row with its three indexes. A backup that includes history passes the 1 GiB restore limit in a busy month.
10. Each query also went into the current minute's `StatCounter`: a lower-cased copy of the name and a dictionary entry for each new name, client, and type in the minute, which misses pay most, and every minute was written to its own tables every 10 seconds.

## DNS query path

`DnsPerf run`, 30 s at 1,000 queries a second, 3 runs per case, history on (the default) and off. Bytes per query is the steepest 20 s of allocation during the load, from a GC probe in the server. Latency tails here move with whatever else the machine is doing; allocation doesn't.

| Case | History | p50 ms | p99 ms (3 runs) | Server CPU | RSS MiB | Bytes per query |
|---|---|---|---|---|---|---|
| 90% cache hits | off | 0.13 | 1.64 / 0.76 / 0.91 | 17.5% | 167 | 3,958 |
| 90% cache hits | on | 0.13 | 0.99 / 0.72 / 5.64 | 19.1% | 163 | 10,587 |
| 90% misses | off | 0.39 | 3.29 / 3.75 / 4.87 | 31.8% | 188 | 14,115 |
| 90% misses | on | 0.38 | 10.58 / 3.02 / 3.93 | 33.7% | 180 | 20,940 |

Recording adds about 6.6 KB per query (+167% on cache hits) and no measurable CPU or median latency. Under CPU contention from other processes, history-on runs showed p99 of 16 to 34 ms at every rate, but quiet runs don't separate on and off, so treat the extra allocation as GC pressure rather than a proven latency cost. At 10,000 cache hits a second the server used 108% of one core with p50 0.25 ms; throughput isn't a concern at home rates.

### Before and after on one machine

Removing `StatsManager` (10 in the table above): 90daed59 against b35030f7, each built with the allocation log described under [How to repeat](#how-to-repeat), run back to back for each case and round so both builds share the machine's load, 3 rounds, on 2026-11-26 from 10:23 to 10:40 with load averages 3.5 to 5.7. Spotlight indexing and `mediaanalysisd` used about one and a half cores throughout, so p99 and CPU sit higher than in the table above; compare the two builds with each other, not with it. A single figure is the median of the 3 runs. Other processes' CPU is per run; the negative and low readings are the `ps` sum missing processes that exited during the load, not a quiet machine.

| Case | History | Build | p50 ms | p99 ms (3 runs) | Server CPU | RSS MiB | Bytes per query | Other processes' CPU (3 runs) |
|---|---|---|---|---|---|---|---|---|
| 90% cache hits | on | before | 0.28 | 1.39 / 1.45 / 1.39 | 28.9% | 157.6 | 10,390 | 160% / 156% / 154% |
| 90% cache hits | on | after | 0.28 | 1.37 / 1.42 / 1.36 | 28.9% | 156.8 | 10,269 | 156% / 150% / 160% |
| 90% cache hits | off | before | 0.29 | 1.38 / 1.41 / 1.37 | 29.3% | 166.2 | 4,002 | 155% / 157% / 158% |
| 90% cache hits | off | after | 0.29 | 1.39 / 1.37 / 1.39 | 28.1% | 161.6 | 3,981 | 158% / 160% / 155% |
| 90% misses | on | before | 0.56 | 5.14 / 5.43 / 5.92 | 46.4% | 181.5 | 22,353 | 165% / 155% / 159% |
| 90% misses | on | after | 0.58 | 5.52 / 4.92 / 4.90 | 46.8% | 173.7 | 21,846 | 161% / 158% / −23% |
| 90% misses | off | before | 0.62 | 5.42 / 6.15 / 6.18 | 48.2% | 186.8 | 13,958 | 157% / −11% / 58% |
| 90% misses | off | after | 0.64 | 5.08 / 4.65 / 5.18 | 47.8% | 178.5 | 13,493 | 158% / 160% / 158% |

Bytes per query fell 1.2% and 0.5% on cache hits and 2.3% and 3.3% on misses, and RSS at the end of the load by 1 to 8 MiB, most on misses. CPU and p50 are within each build's own spread. The misses' p99 came out lower after (4.9 to 5.5 ms against 5.1 to 6.2), but under this much contention that is not a result to rely on.

## Query history API

A config folder seeded with 4.5 million query rows over 30 days (40 devices, names drawn from 100,000 with a skewed spread across 2,000 domains, 13% blocked) and a year of 15-minute buckets. That gives about 60,000 distinct names a day, so `domain_days` holds 1.82 million rows, 40% of the query rows; a home asking for 5,000 to 30,000 names a day gets a much smaller rollup and faster top lists. The seeded buckets hold fixed counts that don't match the seeded rows, so bucket-based counts return different numbers than rows here; the timing is what's measured, and `Counts_ByTimeAndDevice_MatchTheListedRows` covers correctness. Each call was made 6 times; the median is of the last 5. Startup on this folder took 0.65 s.

| Call | Before median ms | After median ms | Delta |
|---|---|---|---|
| Queries page, first page of rows | 2.2 | 2.1 | |
| Queries page, counts, no filter | 1,315 | 15.9 | −98.8% |
| Queries, blocked rows / counts | 2.3 / 1,329 | 1.9 / 15.7 | counts −98.8% |
| Queries, rare rcode rows | 7.1 | 7.9 | |
| Queries, domain rows / counts | 12.9 / 500 | 11.3 / 8.1 | counts −98.4% |
| Queries, device rows / counts | 1.9 / 526 | 2.4 / 9.6 | counts −98.2% |
| Queries, last day rows / counts | 1.6 / 39.0 | 2.1 / 2.3 | counts −94% |
| Domain seen today | 13.0 | 13.2 | |
| Overview 24 h: chart / top blocked / top devices | 5.2 / 23.1 / 2.6 | 6.0 / 16.1 / 2.9 | top blocked −30% |
| Overview 7 d: chart / top blocked | 26.1 / 154.6 | 28.4 / 78.9 | top blocked −49% |
| Overview 30 d: chart / top blocked / top domains / top devices | 104 / 679 / 2,753 / 56 | 106 / 307 / 847 / 56 | −55% / −69% |
| Overview 1 y: chart / top blocked | 668 / 715 | 624 / 309 | top blocked −57% |
| Export, last day (15 MB) | 686 | 679 | |

## Thread pool starvation

DNS answers run on the shared thread pool, and every SQLite call blocks a pool thread for its whole run: `Microsoft.Data.Sqlite`'s async methods work synchronously. When slow history requests hold every pool thread, DNS answers queue behind them until the pool grows, which it does slowly. Upstream avoided this with dedicated DNS threads (two `IndependentTaskScheduler`s, one thread per core) and a raised pool minimum, both removed in e68af6e8 to cut CPU.

`starve.sh`: the seeded month, DNS at 200 queries a second (90% hits) for 30 s alone and then for 30 s while 8 `curl` loops hit no-filter counts, HTTPS-type counts, 30-day top domains, and the 1-year chart. `DOTNET_PROCESSOR_COUNT` sizes the pool as for that many cores; it doesn't pin the process.

| Build | Cores | Pool minimum | DNS alone p50 / p99 ms | With API loops: timed out | p50 / p90 / p99 ms |
|---|---|---|---|---|---|
| e315f9d4 | 4 | default (4) | 0.18 / 1.49 | 868 of 5,999 (14.5%) | 88 / 1,062 / 1,870 |
| e315f9d4 | 4 | 64 | 0.20 / 1.39 | 0 | 0.12 / 0.42 / 2.59 |
| e315f9d4 | 14 | default (14) | 0.14 / 1.16 | 0 | 0.12 / 0.41 / 2.55 |
| `perf-history` | 4 | default (4) | 0.14 / 0.90 | 0 | 106 / 405 / 622 |
| `perf-history`, the four `QueryHistory` reads on 2 threads of their own | 4 | default (4) | 0.14 / 1.16 | 0 | 0.10 / 0.31 / 0.52 |
| `perf-history`, every database call on 2 threads per database | 4 | default (4) | 0.14 / 1.29 | 0 | 0.11 / 0.32 / 0.53 |

Faster queries don't fix it: on the branch each loop just comes round more often, so 4 or more pool threads stay blocked. Running the database work on threads of its own does: `Data/DatabaseThreads.cs` is a `TaskScheduler` with two dedicated threads per database, and `Database.RunAsync` runs a unit of work (open, commands, commit) there. The second-to-last row converted only the four `QueryHistory` methods those loops call; the last converts every connection `DnsServerCore` opens, migrations included, and measures the same (taken 2026-11-26 with load averages 3.96 / 5.70 / 6.87 at the start). Against the default-pool row at e315f9d4, DNS under the API loops goes from 14.5% timed out and p99 1,870 ms to none timed out and p99 0.53 ms. The cost moves to the API: heavy history requests queue behind each other, so each loop completed 17 to 38 calls in 30 s instead of up to 464. The same mechanism failed `RateLimitTests` and `SecondaryZoneTests` in full test runs on the branch: their loopback servers waited 10 s behind 109 queued work items with all 14 pool threads busy, and the full run passes with `DOTNET_ThreadPool_ForceMinWorkerThreads=64`.

## Core blocking

`DnsPerf run --block-list`, 30 s at 1,000 queries a second, 90% misses, history on.

| List | Idle RSS MiB | p50 ms | p99 ms | Server CPU |
|---|---|---|---|---|
| none | 128 | 0.41 | 3.49 | 33.1% |
| 1,000,000 domains | 337 | 0.39 | 3.66 | 33.9% |

Lookups don't register. Memory does.

### Refresh under load, before and after the compact list

The same case with `--refresh-at 10`, which asks for a refresh 10 s into the load and reports the queries sent until the list is read again apart from the rest. 8a5dab10 against the compact `DomainSet` on top of it, built in a detached worktree and the main checkout and run back to back for each case and round (`--app`, `--resolutions-per-core 16`), 3 rounds, on 2026-11-26 from 11:00 to 11:08 with load averages 2.0 to 5.7. A single figure is the median of the 3 runs; other processes' CPU is per run.

| Case | Build | Idle RSS MiB | Peak RSS MiB | RSS at end MiB | p99 ms, whole load | Queries during refresh: p99 / max ms | Server CPU | Other processes' CPU (3 runs) |
|---|---|---|---|---|---|---|---|---|
| no refresh | before | 346.8 | 346.8 | 321.5 | 3.11 | | 36.4% | 61% / 39% / 94% |
| no refresh | after | 318.1 | 330.7 | 286.7 | 2.43 | | 29.9% | 72% / 53% / 79% |
| refresh | before | 333.7 | 565.7 | 525.4 | 3.53 | 12.82 / 14.15 (of 310 to 436 sent) | 30.2% | 83% / 108% / 150% |
| refresh | after | 319.8 | 421.3 | 421.0 | 2.45 | 1.73 / 2.55 (of 310 to 319 sent) | 34.7% | 75% / 64% / 68% |

Each refresh read the list 0.3 to 0.4 s after it was asked for, with no timeouts in either build. The p99 of the queries sent during it went from 13.6 / 12.7 / 12.8 ms to 1.7 / 1.4 / 4.2 ms, most likely because the old set's million strings made the garbage collections during the build and after the swap far heavier; that wasn't traced. A refresh adds about 100 MiB to RSS at its peak instead of about 230, and that memory stays held after it. Idle RSS, about 320 MiB against 128 with no list and 46 MB of live heap, is mostly heap the runtime kept after reading the list: each line read makes two or three strings, an estimated 150 MB of garbage for a million lines.

## Not measured yet

- Zone edits on a large zone, which rewrite the whole zone in `porter.db` on save.

## How to repeat

Machine: Apple M3 Max, 14 cores, 96 GB, macOS, .NET 10. A small home server will be several times slower on every number above. Runs were taken on 2026-11-25 from a detached worktree at 8f703649, with another session's builds running on the same machine.

Build from the real path, not through the `/tmp` symlink: building as `/tmp/...` on macOS dropped `DnsServerCore`'s project references from the restore, which left the SQLite provider out of the server's output and the library out of `DnsPerf`'s.

These runs needed `DnsPerf` to work off Linux (RSS and threads through `Process`, machine CPU from `ps`), `run --no-history`, and `config --folder`, which writes a loopback-only config folder and keeps it; [tools/perf/README.md](tools/perf/README.md) covers each.

```sh
T=tools/perf/DnsPerf/bin/Release/net10.0/DnsPerf.dll
dotnet $T run --qps 1000 --hit-ratio 0.9 --duration 30 --idle 5 [--no-history]
dotnet $T run --qps 1000 --hit-ratio 0.1 --duration 30 --idle 5 [--no-history]
dotnet $T run --qps 1000 --hit-ratio 0.1 --duration 30 --idle 5 --block-list 1000000
```

The history API and starvation numbers come from `tools/perf/hist-bench.sh` and `tools/perf/starve.sh`, which seed a folder written by `DnsPerf config` with `tools/perf/seed.sql` and time it with `curl`; the README there says how.

```sh
tools/perf/hist-bench.sh after /tmp/perf-results
tools/perf/starve.sh after /tmp/perf-results 4
tools/perf/starve.sh before /tmp/perf-results 4 ../porterdns-before   # another worktree's build, this one's tools
```

### Allocation probe

The per-query recording numbers come from a scratch xUnit test in `DnsServerCore.Tests`, not kept, run in Release with build servers shut down. It opens a `QueryHistory` on a fresh config folder with a device lookup that allocates nothing, and reads `GC.GetAllocatedBytesForCurrentThread` around the work:

- `AnswerJson`, called through reflection on one cached response (so the address's text is already cached, as for a cache hit): 20,000 warm-up calls, then the lowest of 5 runs of 10,000 calls (`Allocations.LowestOf`), divided by 10,000.
- `Record`: 20 rounds of 2,000 queries for a cached one-record answer, each from a new `IPEndPoint`, as each packet brings, with a flush before each round and outside the count. The figure is the lowest round after the first two, divided by 2,000, so it includes the pending list's growth.

### Allocation log in the server

The DNS query path's bytes per query come from a scratch file, not kept, added to `DnsServerApp` for the run: a `[ModuleInitializer]` that, when `PERF2_ALLOC_LOG` is set, starts a background thread writing the elapsed milliseconds and `GC.GetTotalAllocatedBytes()` to that path plus the process id once a second. `DnsPerf` passes its environment to the server. The figure is the steepest 20 s among the last 31 samples, which are the load, since `DnsPerf` kills the server when the load ends, divided by 20,000 queries.

To compare two builds under the same load, build each in its own detached worktree with that file, and run every case on one and then the other in each round, pointing `DnsPerf run` at each with `--app <worktree>/DnsServerApp/bin/Release/DnsServerApp.dll` and `--resolutions-per-core 16`, since the config is written by this checkout's `DnsServerCore`.
