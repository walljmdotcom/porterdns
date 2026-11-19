# Engine performance baseline

The "before" numbers for the phase 2 fixes in [PLAN.md](../../PLAN.md), taken on 2026-11-18 before any of them, with `DnsPerf run` (see [README.md](README.md)).

This is not the laptop the plan's numbers came from, so compare a later run on this machine against this file, not against the plan. The laptop's finding that lowering `maxConcurrentResolutionsPerCore` from 100 to 4 cut CPU by 59% at 1,000 queries per second did not repeat here: it cut CPU by 10%, though it lowered p50 latency from 2.1 to 1.1 ms and peak threads from 106 to 41.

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

Every run used the defaults for the rest: 30 seconds of load, 100 hot names, a 2-second timeout, 4 client sockets, 10 seconds of idle sampling, and `maxConcurrentResolutionsPerCore` 100 unless given. "Misses" is a hit ratio of 0.1 and "hits" is 0.9.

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
