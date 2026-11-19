# Customization plan

What PorterDNS changes from upstream Technitium, and in what order. This is a worklist: delete an item once it lands on main, and record removed features in the skip list in [UPSTREAM.md](UPSTREAM.md), except features that move into the core.

The goal is a pared-down server for one home network, with an HTTP API and web console built for how it's used. Only upstream security fixes get ported, so changes here can restructure or rewrite upstream code wherever that serves the goal.

## Contents

- [What stays](#what-stays)
- [Decisions](#decisions)
- [Phases](#phases)
- [Open questions](#open-questions)

## What stays

- `TechnitiumLibrary/` is not changed. Its local-changes list in UPSTREAM.md stays empty.
- The DNS engine in `DnsServerCore/Dns/`: resolver, cache, zones, DNSSEC, transports. It changes where blocking, query logging, and device tracking hook into it, plus the forwarder and statistics work in the phases below.
- DHCP (`DnsServerCore/Dhcp/`), with full scope, lease, and reservation management in the new console.
- Primary, secondary, and stub zones.
- Sign-in through OIDC single sign-on to Keycloak, which upstream already supports, plus a local admin account for when Keycloak is down.
- The DNS apps AdvancedForwardingApp, AutoPtrApp, and DnsRebindingProtectionApp, built from source in the solution.

## Decisions

Settled by Boss.

- **The API and console are redesigned, not extended.** The new HTTP API is built beside the old one under its own path prefix. The new console uses only the new API. Once every page has moved, the old API, the old console (`DnsServerCore/www/`), and `APIDOCS.md` are deleted.
- **The console is plain JavaScript with no build step**: ES modules and hand-written CSS, no framework, no bundler, no third-party packages. [mockups/console/](mockups/console/) sets the design.
- **Blocking moves into the core.** AdvancedBlockingApp's model (groups, per-device mapping, block lists, allowed and blocked domains, regex rules, adblock format) becomes a server feature with its own API. The built-in blocking and the separate Allowed and Blocked lists go away.
- **Query logging moves into the core.** SQLite logging becomes built in, and QueryLogsSqliteApp goes away.
- **Devices are identified by MAC from the host's ARP table**, named from reverse DNS until renamed in the console. DHCP leases add names when Porter runs DHCP.
- **The Prometheus metrics endpoint stays.** Grafana scrapes it, so the new API carries it over with the same metric names before the old API is deleted.
- **The work runs from this plan and short design docs** in `docs/`, one phase at a time, without the SDEV workflow.

## Phases

`DnsServerCore.Tests` pins the behavior the server had before any rewrite: config compatibility with upstream 15.6.2 files, blocking decisions, queries end to end, zones and DHCP, and auth and sessions. Each phase keeps `dotnet test --solution DnsServer.sln` passing, changes a test only where the phase changes that behavior on purpose, and tests the new API as it builds it. Each phase also closes the coverage gaps listed under it before changing that code. Line coverage before the rewrite was 33% of DnsServerCore. The old API and console have the least (11%), and since phase 9 deletes them, they need no tests. Build no certificates with private keys (see the macOS rule on certificates), so DoT, DoH, and DoQ are tested only where a key-less setup works.

2. **Engine performance.** Measured on 2026-11-18 with a fake upstream and generated load; production on core.home averages under 2% of one core and 290 MiB. Each fix needs a before-and-after measurement under the same load. The query log and statistics costs are fixed in their own rewrite (phase 7).
   - **Resolver workers.** Each cache miss wakes every worker in the resolver pool (`maxConcurrentResolutionsPerCore` × cores, 400 on core.home), and all but one go back to sleep. Lowering the setting from 100 to 4 cut CPU by 59% at 1,000 queries per second. Lower the default, then replace the wake-everyone pattern in how `DnsServer` uses the pool, without changing `TechnitiumLibrary`.
   - **Idle thread spin.** Most remaining CPU was threads spinning while waiting for work: the thread pool minimum the `DnsServer` static constructor raises to 16 per core, and the dedicated scheduler threads. Measure with spinning off and with a lower minimum, and keep what helps.
   - **Cache limit.** The cache's entry limit is checked once a minute, so a burst overshoots it (144,000 entries against a limit of 10,000). Enforce it as entries are added. Also fix the eviction defect `CacheTests.MultiAddressAnswer_IsTrimmedAsUnusedDespiteARecentRead_RecordsCurrentBehavior` pins: `CacheZone.ValidateRRSet` shuffles an A or AAAA set with more than one address and returns before updating `LastUsedOn`, so those answers are evicted as unused however often they're read.
   - **Per-query allocations.** The blocking check rebuilds parent-domain strings for every list, and the rate-limit check allocates two address objects per query. Remove both.
   - The "before" numbers for these fixes are in `tools/perf/baseline.md`, measured with the tools in `tools/perf/` on a 4-core Atom C2558. There, lowering `maxConcurrentResolutionsPerCore` from 100 to 4 cut CPU by only 10% at 1,000 queries per second of misses, and the server fell over at 3,000 per second of misses. Judge each fix on this machine's before and after, not on the laptop's numbers above.
   - Resolution from the root servers is still untested. The root hints come from `named.root` beside the library and are always queried on port 53, so a fake root can't be set up without a production change.
3. **API design doc.** Write `docs/api.md`: resource model, URL scheme and prefix, auth and sessions, errors, pagination, the live stream, and every endpoint the mockup needs. It covers blocking, query log, devices, DHCP, stats, zones, look up and cache, apps, settings, tokens and sessions, the server log, and sign-in. Read the mockup and the AdvancedBlockingApp and QueryLogsSqliteApp code first. Grafana scrapes the Prometheus metrics endpoint today, so the new API keeps it with the same metric names, and the doc says where it lives.
4. **New API foundation and console shell.** The prefix, auth, error format, and JSON conventions from the design doc, plus the console shell (navigation, command palette, theme, toasts, user menu) and the login page with Keycloak and the local admin. Carry over the Prometheus metrics endpoint. New engine work in this phase: API tokens with their own access level instead of their maker's full permissions, one idle sign-out timeout for everyone, and the console's old address staying up for 2 minutes after its address changes. Then the pages the engine already supports:
   - **Zones**, the full editor: per-type record fields, records turned on and off, comments, expiry, zone options (query access, zone transfer, notify, dynamic updates), DNSSEC signing and keys, zone file edit, import, export, clone, convert, and delete.
   - **Settings**, every section in the mockup except Forwarders (phase 8) and Logging (phase 7): recursion, cache, server, encrypted DNS, rate limiting, TSIG keys, the web console, sign-in, and backup and restore with parts to include. Low-level tuning stays API-only.
   - **Look up**: the DNS client against any server and protocol, plus browsing and clearing the cache by name.
   - **System**: app settings, install and uninstall from a zip, API tokens, sessions, the server log, and version info.
   - Coverage gaps to close first: DNSSEC signing and key rollover (`PrimaryZone` 6%), zone convert, clone, and import, conditional forwarder and stub zones (`ForwarderZone` 6%, `StubZone` 14%), NOTIFY sending, dynamic updates (`ProcessUpdateQueryAsync` untested), the group and permission admin endpoints, password change, and the OIDC redirect and token validation that come before the claims step the `Auth/` tests start from.
   - The `Auth/` tests pin two sign-in behaviors that the new sign-in keeps only if Boss decides to. A TOTP code is accepted again after use and up to five minutes either side of now. A returning SSO user who is no longer in any mapped group still signs in, with only the Everyone group.
5. **Device registry and DHCP.** Blocking rules and query counts are per device, so devices come first. MAC from ARP and DHCP leases, names from leases, reverse DNS, or the console, last seen. Then build the Clients, device, and DHCP pages: leases, reservations made from a lease or a device, and the full scope editor. Also fix the full-pool defect the test `ClientTurnedAwayFromAFullPool_GetsNoOfferOnceAnAddressFrees_RecordsCurrentBehavior` pins: `Scope.GetOfferAsync` leaves a placeholder offer for a client it turned away, so that client gets no offer for 60 seconds after an address frees.
   - Coverage gaps to close first: DHCP message handling through the server (`DhcpServer.ProcessDhcpMessageAsync` is untested, since activating a scope binds port 67), and the options no test sends, such as client FQDN, domain search, and parameter request list.
6. **Blocking in the core.** Lists with entry counts, hit counts, and last update, plus presets for well-known lists. Groups and each device's group membership, and rules scoped to everyone, a group, or one device, with hit counts, including pattern rules and bulk import and export. A check-a-domain endpoint that returns a verdict and the matching rule for each group. How blocked queries are answered. A pause that covers all blocking, for the network or one device. Removing a list or changing its address deletes its cached download. Then build the Blocking page.
   - Don't carry over these defects, which the tests in `DnsServerCore.Tests/Blocking/` pin as current behavior. Update those tests when the new code fixes them. The app's Adblock parser keeps the line's case, so `||Ads.Example^` never matches. `||*.name^` is stored with the `*` label and never matches, in both parsers. `||^` blocks the root name, in both parsers. In a built-in allow list, an `@@||x^` line blocks `x`. The app throws on any request with a local end point when its config has no `localEndPointGroupMap`. The app's regex lists keep trailing whitespace in the pattern. From `EndToEnd/`: a blocked answer sets the RA flag to the opposite of the TXT blocking report setting, pausing blocking doesn't pause the app, and the built-in allowed zone overrides the app's blocks for every client.
7. **Query log and statistics in the core.** Each blocked query records the list and rule that matched. Add per-device and per-domain counts, answer-code counts, and a live stream. Statistics are kept in 15-minute buckets. Filters cover time, device, domain, result, type, answer code, and protocol. Also new: hiding device addresses in history (stored hashed), and shipping the server log to Loki. Then build the Queries page, the Overview, and the Logging section of Settings.
   - Coverage gaps to close first: statistics queries (`StatsManager` 27%, every per-period query untested) and query logging, since QueryLogsSqliteApp has no tests.
8. **Forwarders.** Each forwarder gets its own protocol and a health check, with presets for well-known resolvers, and an explicit switch to resolve from the root servers instead. Then build the Forwarders section of Settings.
   - Coverage gaps to close first: conditional forwarding (`ConditionalForwarderResolveAsync` and both forwarder resolve paths are untested).
9. **Remove what the new design replaced.** The old API, the old console (`DnsServerCore/www/`), `APIDOCS.md`, the built-in blocking (`BlockedZoneManager`, `BlockListZoneManager`, `AllowedZoneManager`), AdvancedBlockingApp, and QueryLogsSqliteApp. Add the old API, the old console, and `APIDOCS.md` to the skip list in UPSTREAM.md. Don't skip-list the built-in blocking, AdvancedBlockingApp, or QueryLogsSqliteApp: their upstream security fixes still apply, ported by hand into the core code.

## Open questions

- **Deploying the remaining apps.** With the store gone, the three kept apps need another way onto the server: bundle them in the image and install them on first start, or keep manual zip upload.
- **Unbuilt apps under `Apps/`.** The 22 projects outside the solution don't build. Delete them, or keep them as reference.
- **Where Porter runs on the network.** ARP only sees devices on the same network segment, so a container needs host networking for MAC discovery, and devices behind another router show up by IP only. If Porter takes over DHCP, leases cover this instead.
- **Replacing production.** Whether PorterDNS eventually replaces the Technitium container on core.home, and how its config moves over. PorterDNS reads only the split config format that Technitium v14 and later write, which production on v15.6.2 already uses.
