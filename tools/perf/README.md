# Performance tools

`DnsPerf` measures the DNS engine on one machine, over loopback only. It never talks to a real DNS server. Linux only, since it reads `/proc`.

The fake upstream is `DnsServerCore.Tests/EndToEnd/FakeUpstream.cs`, compiled into `DnsPerf` as a linked file along with `LoopbackPorts.cs`, so the tests and the tools run the same code. `DnsPerf` is in the solution so the zero-warning build covers it. Nothing references it, so it doesn't change what `DnsServerApp` publishes.

Baseline numbers are in [baseline.md](baseline.md).

## Run a measurement

From the repo root:

```sh
dotnet build DnsServerApp/DnsServerApp.csproj -c Release
dotnet build tools/perf/DnsPerf/DnsPerf.csproj -c Release
dotnet tools/perf/DnsPerf/bin/Release/net10.0/DnsPerf.dll run --qps 1000 --duration 30 --hit-ratio 0.1
```

`run` does the following:

1. Starts a fake upstream on a loopback port, answering every A query with 198.51.100.1 and a TTL of 300.
2. Writes a throwaway config folder under `/tmp` with the defaults a first start writes, then sets the fake upstream as the only forwarder, turns DNSSEC validation off (the fake upstream's answers are unsigned), and sets `maxConcurrentResolutionsPerCore` if `--resolutions-per-core` is given, a block list if `--block-list` is given, and client subnet and rate limit settings if `--clients` is given.
3. Starts `DnsServerApp/bin/Release/DnsServerApp.dll` as its own process on that folder, with DNS and the web console on free 127.0.0.1 ports and a random admin password.
4. Asks for each hot name once, waits until a name on the block list is blocked if there is one, waits 2 seconds, then samples the server idle.
5. Sends UDP queries at a fixed rate and samples the server's CPU, RSS, and threads once a second.
6. Prints a summary, kills the server, and deletes the config folder.

Options:

| Option | Default | Meaning |
|---|---|---|
| `--qps` | 1000 | Queries per second, sent on schedule whether or not earlier ones were answered |
| `--duration` | 30 | Seconds of load |
| `--hit-ratio` | 0.1 | Share of queries for hot names, which are cache hits. The rest are new names under `perf.example`, which are misses |
| `--hot-names` | 100 | How many hot names |
| `--resolutions-per-core` | server default | `maxConcurrentResolutionsPerCore` in the server's config. The default is the one in the `DnsServerCore` that `DnsPerf` was built with, which writes the config, so give it when `--app` is an older build |
| `--upstream-delay` | 0 | Milliseconds the fake upstream holds each reply back, as a slow upstream would |
| `--idle` | 10 | Seconds of idle sampling before the load |
| `--timeout` | 2 | Seconds before an unanswered query counts as timed out |
| `--sockets` | 4 | Client sockets the queries are spread over |
| `--app` | Release build | Path to `DnsServerApp.dll`, for example a published copy |
| `--samples` | off | Print the once-a-second samples as CSV |
| `--block-list` | 0 | Generate a block list of this many domains (`ad0.block.example` and up), serve it over HTTP on loopback, name it in an upstream `blocklist.config` that the server imports at its first start, and wait until the server blocks from it before the load. None of the load's names are on it, so every query misses it after trying the name and each parent |
| `--clients` | 0 | Send each query with an EDNS client subnet option holding one of this many /32 addresses from 10.0.0.1 up, in turn, and set the server to take the client's address from that option when the packet comes from loopback. Queries from loopback skip the rate limit check, so this makes them reach it. The IPv4 /32 and /24 limits are set to 100,000,000 queries a minute, so nothing is dropped |
| `--cache-entries` | off | Sign in to the web console as admin and read the cache entry count from the dashboard stats once a second during the load, then print the highest sampled, the count after the load, and the configured limit. With `--samples`, print each reading too. The stats request costs the server some CPU, so leave it off for runs whose CPU is compared |

CPU is a percentage of one core, so 4 fully busy cores read as 400%. The load window ends when the last query is sent. The tool's own CPU is printed too, because it shares the machine with the server, and so is the CPU every other process used during the load. When that last number is high, something else was competing for the cores and the run should be repeated.

## The parts on their own

```sh
# A fake upstream on a fixed port, for a server started some other way.
dotnet tools/perf/DnsPerf/bin/Release/net10.0/DnsPerf.dll upstream --port 5399

# Load against any server already listening.
dotnet tools/perf/DnsPerf/bin/Release/net10.0/DnsPerf.dll load --server 127.0.0.1:5353 --qps 1000 --duration 30

# CPU, RSS, and threads of a process once a second, as CSV.
dotnet tools/perf/DnsPerf/bin/Release/net10.0/DnsPerf.dll monitor --pid 12345
```
