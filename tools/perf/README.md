# Performance tools

`DnsPerf` measures the DNS engine on one machine, over loopback only. It never talks to a real DNS server. On Linux it reads the server's RSS and threads, and the machine's CPU, from `/proc`. Elsewhere it reads the server's through `Process` and sums the machine's from `ps`, which misses processes that exited during the load, so the "other processes" figure reads low there.

The fake upstream is `DnsServerCore.Tests/EndToEnd/FakeUpstream.cs`, compiled into `DnsPerf` as a linked file along with `LoopbackPorts.cs`, so the tests and the tools run the same code. `DnsPerf` is in the solution so the zero-warning build covers it. Nothing references it, so it doesn't change what `DnsServerApp` publishes.

Baseline numbers are in [baseline.md](baseline.md).

## Contents

- [Run a measurement](#run-a-measurement)
- [The parts on their own](#the-parts-on-their-own)
- [Query history scripts](#query-history-scripts)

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
3. Starts `DnsServerApp/bin/Release/DnsServerApp.dll` as its own process on that folder, with DNS and the web UI on free 127.0.0.1 ports and a random admin password.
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
| `--refresh-at` | off | With `--block-list`, sign in as admin and ask the server to download its block lists again this many seconds into the load, then wait until the lists' last download time changes. The report adds the latency and timeouts of the queries sent in that window beside the rest of the load |
| `--clients` | 0 | Send each query with an EDNS client subnet option holding one of this many /32 addresses from 10.0.0.1 up, in turn, and set the server to take the client's address from that option when the packet comes from loopback. Queries from loopback skip the rate limit check, so this makes them reach it. The IPv4 /32 and /24 limits are set to 100,000,000 queries a minute, so nothing is dropped |
| `--no-history` | off | Sign in as admin and turn query history off before the load, to measure the server without recording each query |
| `--cache-entries` | off | Sign in as admin and read the cache entry count from `/api/v1/cache` once a second during the load, then print the highest sampled, the count after the load, and the configured limit. With `--samples`, print each reading too. The request costs the server some CPU, so leave it off for runs whose CPU is compared |

CPU is a percentage of one core, so 4 fully busy cores read as 400%. The load window ends when the last query is sent. The tool's own CPU is printed too, because it shares the machine with the server, and so is the CPU every other process used during the load. When that last number is high, something else was competing for the cores and the run should be repeated.

## The parts on their own

```sh
# A fake upstream on a fixed port, for a server started some other way.
dotnet tools/perf/DnsPerf/bin/Release/net10.0/DnsPerf.dll upstream --port 5399

# Load against any server already listening.
dotnet tools/perf/DnsPerf/bin/Release/net10.0/DnsPerf.dll load --server 127.0.0.1:5353 --qps 1000 --duration 30

# CPU, RSS, and threads of a process once a second, as CSV.
dotnet tools/perf/DnsPerf/bin/Release/net10.0/DnsPerf.dll monitor --pid 12345

# The config folder a run would use, kept, for a server started by hand: DNS on 127.0.0.1:5353, forwarding to a
# fake upstream on 127.0.0.1:5399.
dotnet tools/perf/DnsPerf/bin/Release/net10.0/DnsPerf.dll config --folder /tmp/porter-bench --dns-port 5353 --upstream-port 5399
```

## Query history scripts

These time the history API and check that it doesn't starve DNS, on a month of seeded history. They need zsh, `sqlite3`, and `curl`, and the date arithmetic is BSD `date`'s (macOS). Build `DnsServerApp` and `DnsPerf` in Release first, as above. Each takes an output folder for its results and working config folder, and an optional repo whose Release `DnsServerApp` it runs, so an older build in another worktree can be measured with this one's tools. The server listens on fixed ports (DNS 15353, web 15380, fake upstream 15399; `bench.zsh` sets them), so run one at a time.

| Script | What it does |
|---|---|
| `hist-bench.sh <label> <out> [repo]` | Seeds a fresh folder, starts the server, and times each call the Queries page and Overview make, 6 times each: first call and median of the other 5, in `<out>/api-<label>.txt` |
| `starve.sh <label> <out> <cores> [repo]` | Seeds a fresh folder, starts the server with its thread pool sized for `<cores>` cores (`DOTNET_PROCESSOR_COUNT`, which doesn't pin the process), and loads DNS at 200 queries a second for 30 s alone, then for 30 s while 8 `curl` loops hit the slowest history routes. Results in `<out>/starve-<label>.txt`, and the calls each loop finished in `starve-calls-<label>.txt` |
| `serve.sh <folder> [repo]` | Runs the server on a config folder with the web UI on 127.0.0.1:15380 and the admin password `bench-admin-pass` |
| `api-times.sh <web port> <password>` | The timing half of `hist-bench.sh`, against a server already running |
| `seed.sql` | 4.5 million query rows over 30 days (40 devices, names drawn from 100,000 with a skewed spread across 2,000 domains, 13% blocked) and a year of 15-minute buckets. Their counts are fixed and don't match the rows |

Seeding works on the folder's `history.db` with the server stopped, and then fills the daily sums per name from the seeded rows, as the migration that made them would have, when the build has them.
