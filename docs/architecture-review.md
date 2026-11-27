# Architecture assessment: PorterDNS

> Reviewer: Claude · Date: 2026-11-26 · Scope: `DnsServerCore`, `DnsServerApp`, `DnsServerCore/ui`, tests; `TechnitiumLibrary` only as a dependency · Ref: `main` at f1b18975 · First pass: 2026-11-25 at 8eb9d60c, rechecked here after the planned code work finished · Updated 2026-11-27 at aa231486: F1, F4, F5, and F6 fixed

## Contents

- [1. Executive summary](#1-executive-summary)
- [2. Context](#2-context)
- [3. As-built architecture](#3-as-built-architecture)
- [4. Dimension assessment](#4-dimension-assessment)
- [5. Findings](#5-findings)
- [6. Stress test](#6-stress-test)
- [7. Recommendations and migration plan](#7-recommendations-and-migration-plan)
- [8. What's healthy](#8-whats-healthy)

## 1. Executive summary

The structure still fits the job, and the code work since the first pass closed one finding and half of another. `StatsManager` and `DnsServerCore.HttpApi` are gone, metrics come from `QueryHistory`, and every query is counted once (F2). Upstream's built-in blocking is gone too, so blocked answers no longer borrow an SOA from a deleted manager, though the answer settings still live on `DnsServer` rather than with the rest of blocking (F3). Since this recheck, F1, F4, F5, and F6 are fixed: a `history.db` that fails is moved aside and DNS starts anyway, zone and scope changes save through one route filter, the DHCP server and the API share one zone planner, and a test requires every route to say who may call it. F3 waits for the first change to how blocks are answered.

**Overall verdict:** Healthy

**Top findings:**

| #   | Finding | Severity | Leverage | Area | Status |
| --- | ------- | -------- | -------- | ---- | ------ |
| F1  | DNS waits on every subsystem's start, including the expendable `history.db` | Sev 2 | High | Reliability | Fixed |
| F2  | The old `StatsManager` was a second statistics system on the query path | Sev 3 | High | Data, evolvability | Fixed |
| F3  | Blocking has two owners: `DnsServer` holds how a block is answered, `BlockingManager` the rest | Sev 3 | Low | Boundaries | Narrowed |
| F4  | Zone and DHCP edits persist only when each endpoint remembers to save | Sev 3 | Med | Data | Fixed |
| F5  | The API re-derives which zones the DHCP engine writes, to check grants | Sev 3 | Med | Duplication, security | Fixed |
| F6  | Section permission is opt-in per endpoint, with nothing failing when a route has none | Sev 3 | High (cheap) | Security | Fixed |

**Do first / Leave alone:** Only F3 is left, and it waits for the first change to how blocks are answered. Leave `DnsServer.cs`, `TechnitiumLibrary`, and `IApiHost` alone.

## 2. Context

- **Goals and primary quality attributes:** DNS, DHCP, and ad blocking for one home network. Availability of name resolution matters most (if it stops, the house loses the internet), then correctness of blocking and stored data, then ease of change for Boss and agents. Throughput needs are tiny.
- **Growth trajectory:** Not load. PLAN.md's open list holds UI gaps and untestable paths, and replacing production's Technitium is outside the plan, with notes in `docs/cutover.md`. What's left is occasional hand-ported upstream security fixes, so change cost and the safety of those ports matter more than scale.
- **Stated pain:** None stated for this review.
- **Constraints and history:** One owner. Hard fork of Technitium 15.6.2, nothing shipped yet, so migrations and formats can still change without users to carry. Upstream security fixes get ported by hand into wherever the code lives now.
- **Assumptions:** A production deployment would sit behind Caddy over HTTPS (HTTP/2), as `docs/cutover.md` describes. The repo's `docker-compose.yml` uses `restart: unless-stopped`; production's policy is set in `core-services`, which I didn't read.

## 3. As-built architecture

One process, one main assembly. `DnsServerApp/Program.cs` builds a `DnsWebService` and loops on restart requests. `DnsWebService` is the composition root: `StartAsync` (`DnsWebService.cs:1207`) opens `porter.db` and `history.db`, constructs `DnsServer` and `DhcpServer`, then opens settings, auth, zones, and DHCP, imports upstream's stat files, opens blocking, history, rebinding, forwarding rules, and forwarder health, moves imported upstream files aside, and only then starts the web service, the DNS listeners, DHCP, and the device registries. Each feature's start and stop glue is a `DnsWebService` partial in that feature's folder (`Blocking/DnsWebService.Blocking.cs` and so on).

The DNS engine (`Dns/`, 29k lines, `DnsServer.cs` alone 7.4k) is upstream's. Porter features hook into it through nullable properties set at start (`DnsServer.Blocking`, `QueryAnswered`) and a `DnsServer` partial per hook (`DnsServer.Blocking.cs`, `.History.cs`, `.Forwarding.cs`). A finished query goes on `AnsweredQueryQueue`, whose one thread counts the client's rate and calls `QueryAnswered`, so history work stays off the answering path. The engine still holds about a hundred mutable settings fields, captured into row records and loaded back by `DnsServer.Settings.cs`.

The `/api/v1` endpoints (`Api/`, 66 files) are static `Map` classes taking an `IApiHost`, an interface with one implementation (`DnsWebService`) that exposes each concrete manager. A route-group filter chain in `ApiV1.cs` handles errors, CSRF origin, the caller, and section permission. The web UI (`ui/`) is no-build ES modules; pages don't import each other and reach the server only through `api.js` and three `EventSource` streams.

Data: `porter.db` (settings, auth, zones, DHCP, devices, blocking, rebinding, forwarding) and `history.db` (query log, daily sums per name, and 15-minute counts), each opened unpooled with append-only migrations and typed commands from `.sql` files. Every command runs inside `Database.RunAsync` on two threads of that database's own (`Data/DatabaseThreads.cs`), since SQLite blocks the calling thread even through its async methods.

```mermaid
graph TD
  App[DnsServerApp] --> Web[DnsWebService<br/>composition root]
  Web --> Api[Api /api/v1]
  Web --> Dns[Dns engine<br/>DnsServer, zones, cache]
  Web --> Dhcp
  Web --> Feat[Blocking, History, Devices,<br/>Forwarding, Rebinding]
  Api --> Dns
  Api --> Dhcp
  Api --> Feat
  Api --> Auth
  Dns --> Blocking
  Dns --> Settings
  Dns --> ZoneStorage
  Dns --> Queue[AnsweredQueryQueue]
  Queue --> History
  Dhcp --> Dns
  Dhcp --> Auth
  Feat --> Data[Data: porter.db, history.db<br/>own threads per database]
  Settings --> Data
  ZoneStorage --> Data
  Auth --> Data
  Dns --> Lib[TechnitiumLibrary]
```

**Intended vs actual:** The plan says blocking is in the core; the decisions are, but how a block is answered is still engine settings (F3). Statistics now match the plan: `history.db` holds one set, and every query is counted once. Feature folders importing `DnsServerCore.Api` looked like a reversed edge, but it's only the `DnsWebService.*` start glue living beside each feature, not feature logic depending on endpoints.

## 4. Dimension assessment

| Dimension | Verdict | Notes (evidence) |
| --------- | ------- | ---------------- |
| Modularity and boundaries | healthy | Porter features are one folder each with manager, `*Commands`, `Sql/`. Blocking's answer settings are the exception (F3). |
| Coupling and cohesion | healthy | Endpoint files map one area each. `IApiHost` gives every endpoint every manager, which costs little in one assembly. |
| Dependency direction | healthy | No feature logic depends on `Api`. The engine depends on feature types only through the hooks named above. |
| Data architecture and ownership | healthy | Zones and scopes still keep memory first, unlike Porter's features, but every change marks its zone and one route filter saves it before the reply (F4, fixed). Blocking settings in two tables with two owners (F3). One statistics system now. |
| Layering and abstraction | healthy | Thin endpoints over managers. The DHCP zone rule (`Dhcp/LeaseZones.cs`) and `ReversePtr` moved out of `Api/` (F5, fixed). |
| Cross-cutting concerns | healthy | One filter chain for errors, CSRF, caller, permission; problem responses everywhere. A test requires every route to say who may call it (F6, fixed). |
| Testability | healthy | Real-server harness, upstream-fixture equivalence tests (`Describe` equality), generated SQL validators, a persistence test per zone write path. CI runs the analysis build, the tests, and a publish on every push. |
| Scalability and performance fit | healthy | Immutable `BlockingSnapshot` swapped on write; history batched every 2 s off the query path; database work on its own threads, which took DNS p99 under API load from 1,870 ms to 0.53 ms (perf.md). |
| Reliability and operability | healthy | A `history.db` that fails is moved aside and DNS starts anyway, and a failed start exits non-zero (F1, fixed). Runtime history failures are contained: a failed flush drops that batch and logs, and a failed hand-on skips one query. |
| Security and trust boundaries | healthy | Single chokepoint, per-zone grants, tokens capped by maker's rights, backup needs two delete grants. The DHCP grant check and the server read one zone planner (F5, fixed). |
| Evolvability and change cost | healthy | New feature: one folder plus endpoint plus page. New engine setting: about eight mechanical edits, caught by positional records and the settings round-trip test. |
| Technology currency | healthy | .NET 10, current packages, analyzers in the analysis build. `jmw.database.sqlite` is Boss's own, so its single maintainer is the owner. |
| Fitness for goals | healthy | One process, SQLite, in-memory zones, no-build UI: proportional to a home network. |

## 5. Findings

### F1: DNS waits on every subsystem's start, including the expendable history.db · Sev 2 · Leverage High · Fixed

Fixed by b83b9f27. A `history.db` that fails to open, migrate, or start history is moved aside as `history.db.failed-<UTC time>`, a fresh one is made, the log says so, and DNS starts anyway. `DnsServerApp` exits with code 1 on a failed start. The notice the recommendation asked for was left out, since nothing is subscribed during the start to receive it. The evidence below is as found.

- **Where:** `DnsWebService.StartAsync` (`DnsWebService.cs:1207-1300`), `DataStore.OpenAsync` (`Data/DataStore.cs:123`), `History/DnsWebService.History.cs:35`, `DnsServerApp/Program.cs:138`.
- **Evidence:** `DataStore.OpenAsync` opens and migrates both databases and throws on either. `StatFileImport.ImportOnceAsync(data.History)` and `StartHistoryAsync` run before `_dnsServer.StartAsync`, and `StartHistoryAsync` doesn't catch. Any throw fails the start; `Program.Main` catches it, prints, and returns normally, so the process exits with code 0.
- **Cost:** A damaged `history.db` or a bad history migration leaves the whole house without DNS until someone intervenes. Under the repo's `restart: unless-stopped` it crash-loops; under `on-failure` it wouldn't restart at all, because the exit code says success.
- **Root cause:** Every subsystem shares one failure domain at start, regardless of what its data is worth. Failing closed is right for `porter.db` (zones and blocking). PLAN.md says `history.db` "can grow or be wiped without touching the rest", and the start doesn't treat it that way.
- **Recommendation:** When `history.db` fails to open or migrate, or history fails to start, move the file aside with a timestamp, open a fresh one, log it, and raise a notice. Return a non-zero exit code from `Main` when the start fails.

### F2: The old StatsManager was a second statistics system on the query path · Sev 3 · Leverage High · Fixed

Fixed by b35030f7 and 45cdadee. `QueryHistory.Record` counts every query once, `/api/v1/metrics` writes from `QueryHistory.Totals` (`Api/MetricsEndpoints.cs:69`), `StatsManager` and `DnsServerCore.HttpApi` are deleted, migration `History/0005_DropOldStatistics.sql` drops the old tables, and upstream's stat files import straight into the 15-minute buckets (`Statistics/StatFiles.cs`). perf.md records the before and after.

### F3: Blocking has two owners · Sev 3 · Leverage Low · Narrowed

- **Where:** `Dns/DnsServer.Blocking.cs`, `settings_blocking*` tables (`Settings/Sql/*Blocking*.sql`, written through `SettingsStorage`), `blocking_options` (written by `BlockingManager`), `Api/BlockingEndpoints.cs:918-939`.
- **What changed:** Upstream's built-in blocking and its three zone managers are deleted (ca68e6af), and `DnsServer` now builds its own blocked-answer SOA (`_blockingSoaRecord`). The build break the first pass warned of can't happen.
- **Evidence:** `DnsServer` still holds the enable flag, bypass networks, answer type, TTL, custom addresses, and TXT report switch, and `BlockingAppliesTo` checks the flag and bypass list before asking `BlockingManager`. The blocking endpoint sets `server.BlockingType`, `BlockingAnswerTtl`, and `BlockingBypassList`, then saves through `SaveSettingsAsync`, a separate path from the options `BlockingManager` saves.
- **Cost:** A blocking change that touches how blocks are answered, such as a per-group answer style, spans two owners, two tables, and two saves. Nothing breaks today; the cost lands only when that kind of change comes.
- **Root cause:** The answer settings stayed where upstream's built-in blocking kept them.
- **Recommendation:** Do it with the first change that needs it, not before. Move the answer settings and bypass list into `blocking_options` (new migration copying `settings_blocking*`), and have `BlockingManager` return the answer as well as the verdict.

### F4: Zone and DHCP edits persist only when each endpoint remembers to save · Sev 3 · Leverage Med · Fixed

Fixed by b84a3649 and aa231486. Every `AuthZoneManager` record method, `DeleteZone`, and every `AuthZoneInfo` setter marks its zone with `SaveZoneSoon`. `SaveChangesFilter` on `/zones` and `/dhcp` awaits `SavePendingZonesAsync` after every request but GET or HEAD, and on `/dhcp` writes every scope too, since `Scope`'s setters mark nothing. The per-endpoint saves and `SaveZoneAsync` are gone. `ZoneSavingTests` fails on a new `AuthZoneInfo` setter without a case, and `SaveChangesRouteTests` on a changing route under either path outside the filter. The evidence below is as found.

- **Where:** `Dns/ZoneManagers/AuthZoneManager.cs`, `AuthZoneManager.Storage.cs`, `Dhcp/DhcpServer.cs`, every mutating handler in `Api/Zone*Endpoints.cs` and `Api/DhcpEndpoints.cs`.
- **Evidence:** Porter's own features write SQLite inside the owning method and then publish memory (`BlockingManager`, `ForwardingRules`, `DeviceRegistry`). Zones and DHCP mutate memory and rely on the caller: 12 `SaveZoneAsync` and 6 `SaveScopeAsync` calls in endpoints. Inside `AuthZoneManager`, zone create, delete, convert, and DNSSEC calls mark the zone for saving themselves (`SaveZoneSoon`, lines 478-1504), but the record calls (`SetRecords`, `SetRecord`, `AddRecord`, `UpdateRecord`, `DeleteRecord*`, lines 1632-1800) don't. The rule lives in AGENTS.md. `ZoneStorageTests.EveryNewApiChange_IsInPorterDbWhenItReturns_AndSurvivesARestart` checks a hand-written list of calls.
- **Cost:** A new zone or DHCP endpoint that forgets reports success and loses the change at the next restart, and no test fails unless someone also extends the list.
- **Root cause:** Upstream's memory-first model, with persistence left to callers.
- **Recommendation:** Make every `AuthZoneManager` and `DhcpServer` mutation mark its zone or scope dirty, then flush pending zones and scopes in an endpoint filter on the `/zones` and `/dhcp` groups for non-GET requests, as the old API's middleware did. Delete the per-endpoint saves.

### F5: The API re-derives which zones the DHCP engine writes · Sev 3 · Leverage Med · Fixed

Fixed by 5037a183. `Dhcp/LeaseZones.cs` answers, for a scope and an address, which zone takes the record and whether it must be made. `DhcpServer` writes where it says through one `MakeZone`, which replaced the pasted create-and-grant blocks, and the API checks grants against the same answer over the scope's range. `Api/DhcpZoneWrites.cs` is gone and `ReversePtr` is in `Dns/`. `LeaseZonesTests` checks that the range answer covers every address's answer and that the server writes where the answer says. The evidence below is as found.

- **Where:** `Api/DhcpZoneWrites.cs` against `Dhcp/DhcpServer.cs:800-1040`.
- **Evidence:** `DhcpZoneWrites`' own summary says it works out the zones "the way the engine picks them, so the API can check the caller's grants". The engine's rule lives separately in `DhcpServer`, whose create-a-reverse-zone-and-grant block is also pasted twice (lines 904-947). `DhcpApiTests` pins agreement by example (`ReverseZonesTheEngineWouldWrite_NeedTheSameGrants`, `AWideScope_NeedsTheGrantOfEachReverseZoneInItsRange`).
- **Cost:** If either copy changes, the grant check examines the wrong zones: it refuses a valid save, or lets a scope write into a zone the caller has no grant on.
- **Root cause:** An authorization decision computed from a copy of the logic it authorizes.
- **Recommendation:** One planner in `Dhcp/` that returns, for a scope and address, the zone to write and whether it must be made. `DhcpServer` executes its plan; the API checks grants against the same plan. Move `ReversePtr` out of `Api/` into `Dns/` while there; it is domain logic the API calls.

### F6: Section permission is opt-in per endpoint · Sev 3 · Leverage High (cheap) · Fixed

Fixed by c251dc39. `PermissionFilterTests` walks the route table and fails on any `/api/v1` endpoint without `SectionPermission`, `IAllowAnonymous`, or the new `AnySignedInCaller` marker that `AllowAnySignedInCaller()` adds. The filter still passes an unmarked endpoint; the test is what stops one shipping. The evidence below is as found.

- **Where:** `Api/SectionPermission.cs:146-170`.
- **Evidence:** `SectionPermissionFilter` checks only when the endpoint carries `SectionPermission` metadata, and otherwise passes any signed-in caller. Today every route makes a decision: a group `RequireSection` or `RequirePermission`, or handler checks in `/me`, `/sessions`, `/tokens`, `/events`, and `/system`. No test walks the route table.
- **Cost:** A new route that forgets the annotation ships open to every signed-in user, token included, and nothing fails.
- **Root cause:** Default-allow where the decision is made per route.
- **Recommendation:** Add a test that enumerates the `/api/v1` endpoints from `EndpointDataSource` and requires each to carry `SectionPermission`, `IAllowAnonymous`, or an explicit "signed in, checked in handler" marker. Or make the filter refuse an endpoint with none of the three; same cost, stronger.

## 6. Stress test

| Scenario | Files touched | Knock-on changes | Safety net | Verdict |
| -------- | ------------- | ---------------- | ---------- | ------- |
| Per-group blocked-answer style | migration, `Blocking/Sql`, `BlockingCommands`, `BlockingManager`, plus `Settings/`, `DnsServer.Settings.cs`, `DnsServer.Blocking.cs`, endpoint, `blocking.js` | Crosses the F3 split | Blocking and end-to-end tests | Wider than it should be |
| New DNS engine setting | migration, settings SQL, `SettingsCommands` row, `DnsServer` field, capture, load, endpoint, `settings.js` | Mechanical | Positional records fail the build on a missed field; `SettingsRig` round trip | Acceptable |
| New zone-mutating endpoint | endpoint in the `/zones` group | None: the group's filter saves it | `SaveChangesRouteTests`, `ZoneSavingTests` | Healthy since F4's fix |
| New Prometheus metric | `History/QueryTotals.cs`, `Api/MetricsEndpoints.cs` | None | `MetricsTests` | Healthy |
| Port an upstream engine security fix | `DnsServer.cs`, zone managers | None, engine kept in upstream's shape | Engine and end-to-end tests, CI on the push | Healthy |

### Adversarial probes

- **Single points of failure:** `porter.db` at start, by design. `history.db` no longer is one (F1, fixed). At runtime, history and Loki failures are contained, the blocking snapshot keeps answering when a list refresh fails, and a stopped DNS server now closes the connections it accepted.
- **Unbounded buffers:** `AnsweredQueryQueue`'s channel and `QueryHistory`'s pending rows have no cap. If finished queries arrive faster than one thread hands them on, or a flush waits long enough behind API reads on the two history threads, memory grows until the backlog clears, and nothing reports the depth. At home rates this shouldn't happen, and I haven't measured the rate at which it would; a `DnsPerf` run at rising load would settle it. The cheap fix, if it does, is a bounded channel that drops the oldest item and counts the drops into the metrics.
- **Technology-choice challenges:** SQLite's case against it is one writer per database; here `BEGIN IMMEDIATE`, a handful of writers, and dedicated threads make that a non-issue. The cost moved to the API: heavy history reads queue behind each other (perf.md). In-memory zones with snapshot persistence: the case against was F4, fixed without changing the model. No-build UI: the case against is no JS test runner; logic stays thin, so it holds.
- **Assumptions the design depends on:** Zones fit in memory and save as whole-zone rewrites (code fix if wrong). `history.db` is expendable (the start honors it since F1's fix). The web UI is served over HTTP/2: on plain HTTP/1.1, Overview and Queries hold two event streams per tab, so three tabs reach the browser's six-connection limit (code fix: share the shell's stream). Caddy in front, as `docs/cutover.md` plans, makes this hold.
- **Brittleness at likely change:** Blocking is the most likely area to keep changing, and how a block is answered still has a second owner (F3).
- **Restore:** A restore is checked before staging and swapped at the next start, with no automatic rollback if that start fails. The check makes that unlikely; F1's non-zero exit at least makes the failure visible.

## 7. Recommendations and migration plan

### Target architecture

- History is a degradable subsystem: DNS starts without it rather than not at all.
- Blocking is one owner: `BlockingManager` decides and answers; `DnsServer` calls it.
- Zones and scopes mark themselves dirty; the route group flushes them.
- DHCP's DNS targets come from one planner both the engine and the API use.
- Every route declares its permission decision, enforced by a test or the filter.

### Sequenced roadmap

Steps 1 to 4 are done (c251dc39, b83b9f27, b84a3649, 5037a183). Step 5 is open.

| Order | Step | Addresses | Approach | Effort | Independently shippable? |
| ----- | ---- | --------- | -------- | ------ | ------------------------ |
| 1 | Route-table permission test | F6 | Fitness test, optionally default-deny | S | yes |
| 2 | Degradable `history.db`, non-zero exit on failed start | F1 | Move aside and recreate on failure | S | yes |
| 3 | Dirty-marking in the managers, flush filter on `/zones` and `/dhcp` | F4 | Add the filter, keep the per-endpoint saves until `ZoneStorageTests` passes without them, then delete them | M | yes |
| 4 | DHCP DNS target planner | F5 | Extract from `DhcpServer`, point the API at it, delete `DhcpZoneWrites` | M | yes |
| 5 | Move blocked-answer settings into `BlockingManager` | F3 | New migration copies `settings_blocking*` into `blocking_options`; do it with the first change to how blocks are answered | M | yes |

None needs a rollback plan beyond reverting the commit, since nothing has shipped. Step 5 changes the `porter.db` schema through a new migration only.

### Fitness functions

- The route-table permission test (step 1), in `PermissionFilterTests`.
- The save sweep (after step 3), in `SaveChangesRouteTests`: every non-GET route under `/zones` and `/dhcp` sits in the flushing group, except the zone grants route, which changes grants and saves them itself. `ZoneStorageTests` keeps its list as a check that each change survives a restart.

### Leave alone

- `DnsServer.cs` and the zone managers. Large, but upstream's stable engine with low Porter churn; splitting it would make hand-porting security fixes harder for no change-cost gain.
- `TechnitiumLibrary`. Vendored and unchanged by policy.
- `IApiHost`. A service locator over concrete managers with one implementation, but in one assembly with a real-server test harness it costs little. Don't add fakes for it.
- The engine's settings fields and capture and load code. About eight edits per setting, all caught by the build or the round-trip test.

## 8. What's healthy

- Each Porter feature owns its data: manager, `*Commands`, `Sql/`, append-only migrations, and a generated validator per command against the migrated schema.
- The query path stays fast: blocking reads an immutable snapshot, finished queries go to their own thread, history batches writes every 2 seconds with bounded loss on failure, and database work runs on threads the DNS answers never wait for.
- One filter chain handles errors, CSRF, the caller, and permission for every `/api/v1` route.
- Upstream imports are proven lossless by comparing `Describe` of the imported data with the fixture read straight from upstream's files.
- Restore stages checked files and swaps them at the next start instead of under a running server.
- The UI's pages are independent modules that reach the server only through `api.js`, with page state in the URL.
- `StartAsync` spells out its order and why each step sits where it does.
- CI checks every push with the analysis build, the tests, and a publish.

Keep those when acting on the findings: F4's fix should move zones toward the pattern the Porter features already use, not invent a third.
