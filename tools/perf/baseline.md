# Engine performance baseline

Before-and-after numbers for the engine performance fixes, which were phase 2 of [PLAN.md](../../PLAN.md), taken with `DnsPerf run` (see [README.md](README.md)). The first table was taken on 2026-11-18 before any of them.

The plan's first measurements were taken on a laptop, not this machine, so compare a later run on this machine against this file. The laptop's finding that lowering `maxConcurrentResolutionsPerCore` from 100 to 4 cut CPU by 59% at 1,000 queries per second did not repeat here: it cut CPU by 10%, though it lowered p50 latency from 2.1 to 1.1 ms and peak threads from 106 to 41.

## Contents

- [Machine](#machine)
- [Commands](#commands)
- [Results](#results)
- [Resolver workers](#resolver-workers)
- [Idle thread spin](#idle-thread-spin)
- [Cache limit](#cache-limit)
- [Per-query allocations](#per-query-allocations)

## Machine

- CPU: Intel(R) Atom(TM) CPU C2558 @ 2.40GHz, 4 cores (`/proc/cpuinfo`: 4 processors).
- Memory: 7.7 GiB.
- OS: Debian 12, Linux 6.1.0-56-amd64.
- .NET: SDK 10.0.404, runtime 10.0.15. The server runs with the workstation GC, as `DnsServerApp`'s runtimeconfig sets nothing else.
- The server, the load generator, and the fake upstream share the 4 cores. Another user's builds ran on the machine at the same time, so every run below was repeated until other processes used under 30% of one core during its load. Runs above that were discarded.

## Commands

From the repo root:

```sh
dotnet build DnsServerApp/DnsServerApp.csproj -c Release
dotnet build tools/perf/DnsPerf/DnsPerf.csproj -c Release
T=tools/perf/DnsPerf/bin/Release/net10.0/DnsPerf.dll
dotnet $T run --qps 200 --hit-ratio 0.1
dotnet $T run --qps 1000 --hit-ratio 0.1
dotnet $T run --qps 3000 --hit-ratio 0.1
dotnet $T run --qps 200 --hit-ratio 0.9
dotnet $T run --qps 1000 --hit-ratio 0.9
dotnet $T run --qps 3000 --hit-ratio 0.9
dotnet $T run --qps 1000 --hit-ratio 0.1 --resolutions-per-core 4
```

Every run used the defaults for the rest: 30 seconds of load, 100 hot names, a 2-second timeout, 4 client sockets, 10 seconds of idle sampling, and `maxConcurrentResolutionsPerCore` 100 unless given. `DnsPerf` now defaults to the server's own default, so pass `--resolutions-per-core 100` to repeat these. "Misses" is a hit ratio of 0.1 and "hits" is 0.9.

## Results

CPU is a percentage of one core, over the 30 seconds of load. RSS is at the end of the load.

| Run | Answered/s | Timed out | p50 ms | p99 ms | Server CPU | RSS MiB | Threads max | Upstream queries | Tool CPU | Other CPU |
|---|---|---|---|---|---|---|---|---|---|---|
| 200 misses | 200.0 | 0 | 1.82 | 8.65 | 122% | 125 | 52 | 5,439 | 31% | 12% |
| 1,000 misses | 999.9 | 0 | 2.14 | 47.50 | 249% | 151 | 106 | 27,062 | 58% | 18% |
| 3,000 misses | 425.6 | 77,231 | 30.26 | 1999.46 | 237% | 295 | 106 | 52,833 | 58% | 9% |
| 200 hits | 200.0 | 0 | 0.43 | 4.02 | 54% | 119 | 48 | 546 | 13% | 2% |
| 1,000 hits | 999.9 | 0 | 0.36 | 6.07 | 153% | 121 | 73 | 2,999 | 25% | 15% |
| 3,000 hits | 2999.9 | 0 | 0.39 | 10.75 | 225% | 135 | 91 | 9,001 | 42% | 6% |
| 1,000 misses, 4 per core | 999.9 | 0 | 1.14 | 35.44 | 223% | 154 | 41 | 27,010 | 68% | 15% |

Idle, before each load, the server used 1.4% to 2.4% of one core, with 102 to 108 MiB RSS and 28 to 39 threads.

At 3,000 misses a second the server falls over: it answers 426 a second, 344 of those as SERVFAIL, and the rest time out, while RSS climbs to 295 MiB. The server is the limit, not the fake upstream. On its own, in a separate process, the fake upstream answered 3,000 queries a second for 15 seconds with a p99 of 6.2 ms and none lost:

```sh
dotnet $T upstream --port 5399
dotnet $T load --server 127.0.0.1:5399 --qps 3000 --duration 15 --hit-ratio 0 --hot-names 1
```

Per query, the 200-a-second miss run cost more than twice what the 1,000 one did: 122% of a core against 249% for five times the queries. Much of the cost of a miss does not grow with the rate, which is what every resolver worker waking for each miss would predict (see Resolver workers below). These runs don't show that cause directly.

## Resolver workers

Before: the server queued each resolution on `TechnitiumLibrary`'s `TaskPool`, which starts `maxConcurrentResolutionsPerCore` × cores readers (400 here at the old default of 100) on one bounded channel. Each reader loops on `ReadAllAsync`, which is `WaitToReadAsync` then `TryRead`, and a write to a channel with no reader blocked in `ReadAsync` completes every pending `WaitToReadAsync`. So every queued resolution woke all idle readers, each woken reader queued a continuation onto the 4 resolver scheduler threads, and all but one found the channel empty and waited again. A scratch program with the same reader loop counted 1, 16, and 400 wakes per item for 1, 16, and 400 readers.

After: `DnsServerCore/Dns/ResolverWorkerPool.cs`. Queuing an item starts a worker on the resolver scheduler only when fewer than the limit are running, and a worker exits when the queue is empty, so a queued resolution wakes nothing and an idle server holds no worker tasks. The limit, the queue size (limit × 50), query coalescing through `_resolverTasks`, and dropping a query when the queue is full are unchanged. Changing the limit now applies to the running pool instead of starting a second pool beside the old one. The default `maxConcurrentResolutionsPerCore` is 16; a `dns.config` that holds a value keeps it.

Runs were taken on 2026-11-18, repeated until other processes used under 30% of one core during the load, with discarded runs not shown. Each row is the mean of two accepted runs, three for the 200-a-second "before" row. Other CPU is the range over those runs. "Before" is commit 6118112e with the limit at its old default of 100; "after" is the new pool at the new default of 16.

| Run | Build | Answered/s | Timed out | p50 ms | p99 ms | Server CPU | Threads max | Other CPU |
|---|---|---|---|---|---|---|---|---|
| 200 misses | before | 200.0 | 0 | 1.81 | 8.77 | 118% | 59 | 19% to 28% |
| 200 misses | after | 200.0 | 0 | 1.50 | 6.84 | 89% | 28 | 7% to 10% |
| 1,000 misses | before | 999.9 | 0 | 2.32 | 60.19 | 257% | 106 | 9% to 13% |
| 1,000 misses | after | 999.9 | 0 | 1.04 | 20.08 | 212% | 33 | 16% to 21% |
| 3,000 misses | before | 420.4 | 77,387 | 32.51 | 1999.68 | 240% | 98 | 13% to 14% |
| 3,000 misses | after | 1223.1 | 53,307 | 1506.30 | 1998.98 | 249% | 94 | 21% to 25% |
| 1,000 hits | before | 999.9 | 0 | 0.35 | 5.65 | 155% | 59 | 8% to 11% |
| 1,000 hits | after | 999.9 | 0 | 0.36 | 3.71 | 141% | 30 | 17% to 18% |
| 1,000 misses, 50 ms upstream | before | 999.9 | 0 | 53.81 | 73.10 | 223% | 106 | 5% to 6% |
| 1,000 misses, 50 ms upstream | after | 999.9 | 0 | 53.06 | 74.39 | 176% | 39 | 4% to 21% |

At 1,000 misses a second the server uses 18% less CPU, half the median latency, a third of the p99, and a third of the threads. At 200 a second it uses 25% less. At 3,000 misses a second it still falls over, since the machine is out of CPU, but answers about three times as many queries. Its p50 rises because those extra answers arrive late; before, they timed out and weren't counted.

### Choosing the default

With the wake-ups gone, a higher limit costs nothing while idle, so the limit only caps how many resolutions run at once. The new pool at three limits, mean of two accepted runs each:

| Run | Limit per core | Answered/s | Timed out | p50 ms | Server CPU |
|---|---|---|---|---|---|
| 1,000 misses | 4 | 999.9 | 0 | 1.05 | 213% |
| 1,000 misses | 16 | 999.9 | 0 | 1.02 | 213% |
| 1,000 misses | 100 | 999.9 | 0 | 1.03 | 213% |
| 1,000 misses, 50 ms upstream | 4 | 218.7 | 23,440 | 486.74 | 127% |
| 1,000 misses, 50 ms upstream | 16 | 1000.0 | 0 | 52.97 | 175% |
| 1,000 misses, 50 ms upstream | 100 | 999.9 | 0 | 52.87 | 177% |
| 3,000 misses | 4 | 2036.5 | 28,900 | 415.79 | 252% |
| 3,000 misses | 16 | 1179.2 | 54,622 | 1396.86 | 255% |
| 3,000 misses | 100 | 391.8 | 78,240 | 42.93 | 240% |

The plan suggested 4, but 4 can't keep up with a 50 ms upstream: 900 misses a second at 50 ms each need about 45 resolutions at once, and 4 per core allows 16 on these 4 cores. 16 per core allows 64, keeps up with room to spare, and still sheds an overload far better than 100. CPU at 1,000 misses a second is the same at every limit.

### Commands

`--upstream-delay` and the server-default `--resolutions-per-core` were added to `DnsPerf` for these runs. The "before" server was a published copy of commit 6118112e, given its old limit explicitly because `DnsPerf` writes the config with the `DnsServerCore` it was built with. From the repo root:

```sh
# Before changing any server code, with the tree at 6118112e:
dotnet publish DnsServerApp/DnsServerApp.csproj -c Release -o /tmp/porter-before
dotnet build DnsServerApp/DnsServerApp.csproj -c Release
dotnet build tools/perf/DnsPerf/DnsPerf.csproj -c Release
T=tools/perf/DnsPerf/bin/Release/net10.0/DnsPerf.dll
B="--app /tmp/porter-before/DnsServerApp.dll --resolutions-per-core 100"
dotnet $T run --qps 200 --hit-ratio 0.1 $B
dotnet $T run --qps 1000 --hit-ratio 0.1 $B
dotnet $T run --qps 3000 --hit-ratio 0.1 $B
dotnet $T run --qps 1000 --hit-ratio 0.9 $B
dotnet $T run --qps 1000 --hit-ratio 0.1 --upstream-delay 50 $B
dotnet $T run --qps 200 --hit-ratio 0.1
dotnet $T run --qps 1000 --hit-ratio 0.1
dotnet $T run --qps 3000 --hit-ratio 0.1
dotnet $T run --qps 1000 --hit-ratio 0.9
dotnet $T run --qps 1000 --hit-ratio 0.1 --upstream-delay 50
# The limit sweep, for N in 4 16 100:
dotnet $T run --qps 1000 --hit-ratio 0.1 --upstream-delay 50 --resolutions-per-core N
dotnet $T run --qps 3000 --hit-ratio 0.1 --resolutions-per-core N
dotnet $T run --qps 1000 --hit-ratio 0.1 --resolutions-per-core N
```

## Idle thread spin

Nothing spins while the server is idle. Over 60 idle seconds every build and setting below used 1.1% to 1.3% of one core, and a per-thread sample of an idle "before" server showed its 8 scheduler threads at 0 and only 2 or 3 pool workers alive. The 16-per-core thread pool minimum creates no threads; it only lets the pool add them without its usual delay. The spinning happens under load, each time a thread runs out of work, and there were two kinds:

- Pool workers. A worker that finds no work spins before it sleeps, up to `System.Threading.ThreadPool.UnfairSemaphoreSpinLimit` iterations (70 by default). At low query rates a worker runs out of work after almost every item, so the spin repeats for each query. Setting the limit to 0 cut CPU at 200 misses a second from 90% to 64%.
- The dedicated scheduler threads. `DnsServer` ran its listener loops (UDP, TCP, TLS, and QUIC) and the query handling they start on one `TechnitiumLibrary` `IndependentTaskScheduler` and its resolutions on another, each with one thread per core, so 8 here. Each thread takes tasks from a `BlockingCollection`, whose `SemaphoreSlim` spins before it blocks, and every `await` in that code queued its continuation back onto the scheduler, so each socket completion was handed from a pool thread to a scheduler thread. Running the same code on the thread pool cut CPU at 200 misses a second from 90% to 62%.

`TechnitiumLibrary` is unchanged. The server now runs that work on `TaskScheduler.Default` and creates no `IndependentTaskScheduler`; the resolver threads' above-normal priority goes with them. `DnsServerApp`'s runtimeconfig sets the spin limit to 0 through a `RuntimeHostConfigurationOption`, so no environment variable is needed. The `DnsServer` static constructor no longer raises the pool minimum: with all DNS work on the pool it let the pool grow to 90 threads under overload, which fought over 4 cores. `ServerGarbageCollection` is gone from `DnsServerCore.csproj`, since a library's setting never reached `DnsServerApp`'s runtimeconfig and the server always ran the workstation GC.

### Before and after

Runs were taken on 2026-11-19, repeated until other processes used under 30% of one core during the load, with discarded runs not shown. Each row is the mean of two accepted runs, four for "before" at 1,000 hits. "Before" is commit 6713b398; "after" is this change. Idle is the 60 seconds before the 200-misses load.

| Run | Build | Answered/s | Timed out | p50 ms | p99 ms | Server CPU | Threads max | RSS MiB | Other CPU |
|---|---|---|---|---|---|---|---|---|---|
| Idle, 60 s | before | | | | | 1.3% | 23 | | |
| Idle, 60 s | after | | | | | 1.1% | 15 | | |
| 200 misses | before | 200.0 | 0 | 1.52 | 6.53 | 90% | 29 | 118 | 5% to 6% |
| 200 misses | after | 200.0 | 0 | 1.12 | 5.70 | 38% | 20 | 115 | 23% to 29% |
| 1,000 misses | before | 999.9 | 0 | 1.02 | 16.86 | 212% | 31 | 149 | 9% to 10% |
| 1,000 misses | after | 999.9 | 0 | 0.81 | 11.18 | 103% | 26 | 152 | 23% to 25% |
| 3,000 misses | before | 1363.4 | 49,095 | 1502.14 | 1998.63 | 253% | 90 | 263 | 10% to 11% |
| 3,000 misses | after | 2873.9 | 3,781 | 2.17 | 386.22 | 193% | 29 | 210 | 13% to 15% |
| 200 hits | before | 200.0 | 0 | 0.43 | 3.38 | 50% | 28 | 115 | 4% to 8% |
| 200 hits | after | 200.0 | 0 | 0.35 | 2.25 | 25% | 19 | 113 | 5% to 6% |
| 1,000 hits | before | 999.9 | 0 | 0.35 | 3.69 | 136% | 30 | 119 | 7% to 27% |
| 1,000 hits | after | 999.9 | 0 | 0.33 | 3.61 | 67% | 22 | 119 | 7% to 9% |

Under load the server uses about half the CPU at every rate below overload: 58% less at 200 misses a second and 51% less at 1,000. At 3,000 misses a second it answers twice as many queries, 8% as many time out, and its p50 drops from 1.5 s to 2 ms. Idle CPU doesn't move, since nothing spun while idle.

### Each candidate

From a scratch build of 6713b398 that read the pool minimum and the scheduler choice from environment variables, and from copies of the "before" publish with one property added to `DnsServerApp.runtimeconfig.json`. One accepted run per cell unless noted.

| Candidate | 200 misses CPU | 1,000 misses CPU | 1,000 misses p99 ms | Kept |
|---|---|---|---|---|
| None (before, two runs) | 90% | 212% | 16.86 | |
| Spin limit 0 | 64% | 171% | 16.23 | yes |
| Pool minimum removed | 90% | 209% | 18.48 | yes |
| Pool minimum 4 per core | 88% | | | no |
| Spin limit 0, minimum removed | 65% | 171% | 21.86 | |
| Thread pool instead of the schedulers | 62% | 140% | 13.66 | yes |
| Thread pool, minimum removed | 61% | | | |
| Thread pool, spin limit 0, minimum kept (two runs) | 39% | 102% | 10.46 | |
| Thread pool, spin limit 0, minimum removed (after, two runs) | 38% | 103% | 11.18 | |
| Server GC (`System.GC.Server`) | 85% | 212% | 40.63 | no |
| Non-concurrent GC (`System.GC.Concurrent` false) | 89% | 208% | 32.86 | no |

The pool minimum makes no difference below overload, alone or combined. It decides the overload: with the thread pool and spin limit 0, keeping it gave 2,602 answers a second, 11,924 timeouts, a p99 of 1,852 ms, 91 threads, and 332 MiB, and removing it gave the after row's 2,874, 3,781, 386 ms, 29 threads, and 210 MiB. The server GC used the same CPU with 2.4 times the p99 and 25 to 45 MiB more RSS. The non-concurrent GC used the same CPU with twice the p99.

At 1,000 hits a second, p99 moves within run-to-run spread: before 3.30 to 3.96 ms over four runs, spin limit 0 alone 3.66 to 4.27, the thread pool alone 3.28 to 4.02, the thread pool with spin limit 0 and the minimum kept 3.52 to 4.27 over four runs, and after 3.49 to 3.73.

### Commands

From the repo root. `dotnet publish` writes the runtimeconfig, so the "after" publish carries the spin limit.

```sh
# With the tree at 6713b398:
dotnet publish DnsServerApp/DnsServerApp.csproj -c Release -o /tmp/porter-before
# With this change:
dotnet publish DnsServerApp/DnsServerApp.csproj -c Release -o /tmp/porter-after
dotnet build tools/perf/DnsPerf/DnsPerf.csproj -c Release
T=tools/perf/DnsPerf/bin/Release/net10.0/DnsPerf.dll
# Once with A=/tmp/porter-before and once with A=/tmp/porter-after:
dotnet $T run --app $A/DnsServerApp.dll --qps 200 --hit-ratio 0.1 --idle 60
dotnet $T run --app $A/DnsServerApp.dll --qps 1000 --hit-ratio 0.1
dotnet $T run --app $A/DnsServerApp.dll --qps 3000 --hit-ratio 0.1
dotnet $T run --app $A/DnsServerApp.dll --qps 200 --hit-ratio 0.9
dotnet $T run --app $A/DnsServerApp.dll --qps 1000 --hit-ratio 0.9
```

For a runtime setting, copy `/tmp/porter-before`, add the property to `configProperties` in the copy's `DnsServerApp.runtimeconfig.json`, for example `"System.Threading.ThreadPool.UnfairSemaphoreSpinLimit": 0`, and run the same commands with `A` set to the copy.

## Cache limit

Before: adding an entry only incremented `CacheZoneManager`'s entry count. The limit, `cacheMaximumEntries` (10,000 on a first start), was applied only by the maintenance timer, which runs a minute after the server starts and then a minute after each run ends. That pass removed expired entries, then stale ones, then entries unused for a day, half a day, and so on down to one second, walking the whole cache once per step. An entry used within the last second was never removed. Also, `CacheZone.ValidateRRSet` shuffled an A or AAAA set with more than one address and returned before setting `LastUsedOn`, so those answers looked unused however often they were read.

After: an add that takes the count past the limit queues one trim on the thread pool, and adds while it is queued or running queue nothing more. A trim walks the cache once to collect a key per entry (expired first, then stale, then the rest, each by `LastUsedOn`), sorts the keys, and walks again removing every entry at or below the key that brings the count to 90% of the limit. The 10% gap means a trim runs once per 1,000 new entries at the default limit rather than on every add. The same trim runs from the maintenance timer and when the limit is lowered. If the count passes the limit plus a tenth, the add that did it trims on its own thread unless a trim is already running, because on an overloaded server a queued trim waits behind every queued query. So the count stays at or under 110% of the limit, plus whatever is added during one trim that is already running. The first walk also corrects the count where it ran ahead of the cache, which happens when `SetRecords` drops a stale CNAME or CHILD_NS entry without counting it. `ValidateRRSet` now marks every set it returns before it shuffles.

The query path gains one compare against the limit per added entry. The hit and miss runs at 1,000 a second don't move outside run-to-run spread.

Runs were taken on 2026-11-19, repeated until other processes used under 30% of one core during the load, with discarded runs not shown. Each row is the mean of two accepted runs. "Before" is commit be52e1d9; "after" is this change. The 3,000-a-second runs read the cache count once a second through the dashboard stats, which costs the server a little CPU, so their CPU isn't comparable with the earlier tables. "Entries max" is the highest of those once-a-second readings, so it can miss a peak between them, and "entries end" is read after the load.

| Run | Build | Answered/s | Timed out | p50 ms | p99 ms | Server CPU | RSS MiB | Threads max | Entries max | Entries end | Other CPU |
|---|---|---|---|---|---|---|---|---|---|---|---|
| 1,000 misses | before | 999.9 | 0 | 0.79 | 11.59 | 100% | 155 | 27 | | | 10% to 30% |
| 1,000 misses | after | 999.9 | 0 | 0.79 | 12.63 | 102% | 151 | 24 | | | 12% to 16% |
| 1,000 hits | before | 999.9 | 0 | 0.33 | 3.84 | 66% | 114 | 23 | | | 20% to 22% |
| 1,000 hits | after | 999.9 | 0 | 0.33 | 3.77 | 66% | 114 | 21 | | | 22% to 29% |
| 3,000 misses | before | 2842.2 | 4,730 | 5.12 | 501.37 | 199% | 233 | 32 | 76,121 | 76,799 | 15% to 22% |
| 3,000 misses | after | 2868.0 | 3,957 | 6.61 | 303.73 | 199% | 188 | 28 | 10,222 | 9,223 | 16% to 30% |

At 3,000 misses a second the cache now holds about 10,000 entries instead of 77,000 after 30 seconds, RSS at the end of the load is 45 MiB lower, and p99 drops from 501 to 304 ms. At 1,000 misses a second the before build should end the load holding one entry per miss, about 27,000, since the maintenance timer first runs after the load ends; those runs didn't read the count. The after build trims about once a second there, and its CPU and latency differ from before by less than the spread between two runs of the same build.

A first version that only queued trims read 10,959 in an accepted 3,000-a-second run, at the first crossing of the limit, while the queued trim waited behind queued queries; later readings in that run stayed under 10,100. That is why the add now trims on its own thread past 110%. A discarded run of the final version read 10,974 at the first crossing, under the 11,000 where that starts.

### Commands

From the repo root. The limit is the 10,000 a first start writes, which `DnsPerf` keeps.

```sh
# With the tree at be52e1d9:
dotnet publish DnsServerApp/DnsServerApp.csproj -c Release -o /tmp/porter-cache-before
# With this change:
dotnet publish DnsServerApp/DnsServerApp.csproj -c Release -o /tmp/porter-cache-after
dotnet build tools/perf/DnsPerf/DnsPerf.csproj -c Release
T=tools/perf/DnsPerf/bin/Release/net10.0/DnsPerf.dll
# Once with A=/tmp/porter-cache-before and once with A=/tmp/porter-cache-after:
dotnet $T run --app $A/DnsServerApp.dll --qps 1000 --hit-ratio 0.1
dotnet $T run --app $A/DnsServerApp.dll --qps 1000 --hit-ratio 0.9
dotnet $T run --app $A/DnsServerApp.dll --qps 3000 --hit-ratio 0.1 --cache-entries --samples
```

## Per-query allocations

Before: the built-in block list lowercased the query name and then, for each parent, cut a new string with `Substring` to look it up, once for the allow lists and once for the block lists. The Advanced Blocking app cut the same parent strings once per list. The rate limit check built a `NetworkAddress` for each configured prefix, which masks the address into a new `IPAddress` for every prefix shorter than the full address, and walked the prefix limits through `IReadOnlyDictionary`, which boxes the enumerator. Loopback clients skip the rate limit check, so on a LAN every query paid for it and a loopback benchmark never did.

After: `ParentZoneLookup` in `DnsServerCore.ApplicationCommon` walks the name as a span and looks each parent up through the dictionary's or set's span lookup, returning the matching key string the collection already holds. The built-in lists lowercase into a stack buffer. The rate limit counts are keyed by `ClientSubnet`, a struct holding the masked address bits, the prefix, and the IPv6 scope at /128, and equal exactly when the `NetworkAddress` keys were. The prefix limits are held as `Dictionary`, so the walk uses its struct enumerator. Lookups and counts behave as before, including the pinned defects.

### Allocated bytes

From a scratch xUnit test on 2026-11-19 that called each method 200,000 times after 20,000 warm-up calls and divided `GC.GetAllocatedBytesForCurrentThread` by the count. The built-in lists held 100,000 generated domains plus a one-line allow list; the app group held the same 100,000 as a hosts list. The rate limit check had the server's default prefixes: /32 and /24 for IPv4, /128, /64, and /56 for IPv6.

| Call | Before | After |
|---|---|---|
| Built-in `Query`, not blocked (`www.site42.miss.example`) | 152 | 0 |
| Built-in `IsAllowed`, not allowed (same name) | 152 | 0 |
| Built-in `Query`, blocked at a parent, answer built | 336 | 280 |
| Rate limit check, IPv4 client | 160 | 0 |
| Rate limit check, IPv6 client | 312 | 0 |
| App `IsAllowedAsync`, not allowed | 344 | 40 |
| App `ProcessRequestAsync`, not blocked | 496 | 40 |
| App `ProcessRequestAsync`, blocked at a parent, answer built | 544 | 392 |

The built-in cost grew with the number of labels: one string per parent name, twice per query. A query that is neither allowed nor blocked, from an IPv4 client on the LAN, allocated 464 bytes in these checks and now allocates none. The app's remaining 40 bytes match the size of the IPv4 `IPAddress` that `NetworkAddress.Contains` makes when the app maps the client's /24 to its group.

The same scratch test sent 5,000 sequential queries over loopback to an in-process server, with an EDNS client subnet address so they reached the rate limit check, and divided the whole process's allocated bytes by the count. That includes the client side and every background timer, so it moves by up to about 300 bytes between repeats in the same run. A cache hit with the lists loaded allocated 4,317 bytes before and 3,890 to 3,986 after; with no lists, 4,055 before and 3,889 to 3,905 after. A miss allocated 18,472 before and 17,817 to 18,131 after. Most of a query's allocations are elsewhere: parsing the request, building and writing the response, and statistics.

### CPU and latency

`DnsPerf` gained `--block-list` and `--clients` for these runs (see [README.md](README.md)). Runs were taken on 2026-11-19, repeated until other processes used under 30% of one core during the load, with discarded runs not shown. Each row is the mean of two accepted runs. "Before" is commit 63d25147; "after" is this change. Every run had a built-in block list of 100,000 domains and queries from 50 client subnet addresses, so each query walked the allow and block lists and the rate limit check.

| Run | Build | Answered/s | Timed out | p50 ms | p99 ms | Server CPU | RSS MiB | Threads max | Other CPU |
|---|---|---|---|---|---|---|---|---|---|
| 1,000 misses | before | 999.9 | 0 | 0.83 | 13.48 | 108% | 178 | 26 | 14% to 28% |
| 1,000 misses | after | 999.9 | 0 | 0.82 | 14.67 | 107% | 178 | 27 | 14% to 17% |
| 1,000 hits | before | 999.9 | 0 | 0.35 | 4.31 | 68% | 148 | 22 | 21% to 23% |
| 1,000 hits | after | 999.9 | 0 | 0.35 | 4.37 | 68% | 145 | 22 | 16% to 29% |

CPU and latency don't move outside run-to-run spread. The allocations removed are a few hundred bytes of the 4 to 18 KB each query allocates, so the change shows in the allocation counts, not in these runs.

Left in place, found by reading the code and not measured on their own: `NetworkAccessControl.IsAddressAllowed` and `NetworkAddress.Contains` in `TechnitiumLibrary`, which every ACL check uses (recursion, the reverse proxy list, and the rate limit and blocking bypass lists), box an enumerator and make an `IPAddress` for each network shorter than a full address; `_blockingBypassList` and `_qpmLimitBypassList` are walked through `IReadOnlyCollection`, which boxes the enumerator when either list is set; the app lowercases a query name with `string.ToLowerInvariant`, which allocates only when the name has capitals; and the NXDOMAIN answer for a blocked name cuts its SOA owner with `Substring`, beside the new response it builds anyway.

### Commands

From the repo root.

```sh
# With the tree at 63d25147:
dotnet publish DnsServerApp/DnsServerApp.csproj -c Release -o /tmp/porterdns-before
# With this change:
dotnet publish DnsServerApp/DnsServerApp.csproj -c Release -o /tmp/porterdns-after
dotnet build tools/perf/DnsPerf/DnsPerf.csproj -c Release
T=tools/perf/DnsPerf/bin/Release/net10.0/DnsPerf.dll
L="--block-list 100000 --clients 50"
# Once with A=/tmp/porterdns-before and once with A=/tmp/porterdns-after:
dotnet $T run --app $A/DnsServerApp.dll --qps 1000 --hit-ratio 0.1 $L
dotnet $T run --app $A/DnsServerApp.dll --qps 1000 --hit-ratio 0.9 $L
```

The allocation counts came from a scratch test in `DnsServerCore.Tests` that was not kept: a `LoopbackServer` with the built-in lists set to a generated `file://` list, an `AdvancedBlockingHarness` with the same list, and `GC.GetAllocatedBytesForCurrentThread` around repeated calls to `BlockListZoneManager.Query`, `BlockListZoneManager.IsAllowed`, `DnsServer.HasQpmLimitExceeded`, `App.IsAllowedAsync`, and `App.ProcessRequestAsync`. `ParentZoneLookupTests` and `ClientSubnetTests` now assert that the lookup walk and the rate limit key allocate nothing.
