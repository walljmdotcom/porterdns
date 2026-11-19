# Engine performance baseline

The "before" numbers for the phase 2 fixes in [PLAN.md](../../PLAN.md), taken on 2026-11-18 before any of them, with `DnsPerf run` (see [README.md](README.md)).

This is not the laptop the plan's numbers came from, so compare a later run on this machine against this file, not against the plan. The laptop's finding that lowering `maxConcurrentResolutionsPerCore` from 100 to 4 cut CPU by 59% at 1,000 queries per second did not repeat here: it cut CPU by 10%, though it lowered p50 latency from 2.1 to 1.1 ms and peak threads from 106 to 41.

## Contents

- [Machine](#machine)
- [Commands](#commands)
- [Results](#results)
- [Resolver workers](#resolver-workers)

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

Per query, the 200-a-second miss run cost more than twice what the 1,000 one did: 122% of a core against 249% for five times the queries. Much of the cost of a miss does not grow with the rate, which is what the plan's account of every resolver worker waking for each miss would predict. These runs don't show that cause directly.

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

The plan's 4 can't keep up with a 50 ms upstream: 900 misses a second at 50 ms each need about 45 resolutions at once, and 4 per core allows 16 on these 4 cores. 16 per core allows 64, keeps up with room to spare, and still sheds an overload far better than 100. CPU at 1,000 misses a second is the same at every limit.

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
