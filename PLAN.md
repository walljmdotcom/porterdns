# Customization plan

What PorterDNS changes from upstream Technitium, and in what order. This is a worklist: delete an item once it lands on main, and record removed features in the skip list in [UPSTREAM.md](UPSTREAM.md), except features that move into the core.

The goal is a pared-down server for one home network, with an HTTP API and web console built for how it's used. Only upstream security fixes get ported, so changes here can restructure or rewrite upstream code wherever that serves the goal.

## Contents

- [What stays](#what-stays)
- [Decisions](#decisions)
- [Phases](#phases)

## What stays

- `TechnitiumLibrary/` is not changed. Its local-changes list in UPSTREAM.md stays empty.
- The DNS engine in `DnsServerCore/Dns/`: resolver, cache, zones, DNSSEC, transports. It changes where blocking, query logging, and device tracking hook into it, plus the forwarder and statistics work in the phases below.
- DHCP (`DnsServerCore/Dhcp/`), with full scope, lease, and reservation management in the new console.
- Primary, secondary, and stub zones.
- Sign-in through OIDC single sign-on to Keycloak, which upstream already supports, plus a local admin account for when Keycloak is down.
- What the DNS apps AdvancedForwardingApp, AutoPtrApp, and DnsRebindingProtectionApp do, moved into the core in phase 8.

## Decisions

Settled by Boss.

- **The API and console are redesigned, not extended.** The new HTTP API is built beside the old one under its own path prefix. The new console uses only the new API. Once every page has moved, the old API, the old console (`DnsServerCore/www/`), and `APIDOCS.md` are deleted.
- **The console is plain JavaScript with no build step**: ES modules and hand-written CSS, no framework, no bundler, no third-party packages. [mockups/console/](mockups/console/) sets the design.
- **Blocking moves into the core.** AdvancedBlockingApp's model (groups, per-device mapping, block lists, allowed and blocked domains, regex rules, adblock format) becomes a server feature with its own API. The built-in blocking and the separate Allowed and Blocked lists go away.
- **Query logging moves into the core.** SQLite logging becomes built in, and QueryLogsSqliteApp goes away.
- **Devices are identified by MAC from the host's ARP table**, named from reverse DNS until renamed in the console. Porter runs with host networking on the main segment, so ARP sees its devices; devices behind another router show by IP only. DHCP leases add MACs and names when Porter runs DHCP.
- **The kept apps move into the core.** AdvancedForwardingApp, AutoPtrApp, and DnsRebindingProtectionApp become server features with their own API and console settings, as blocking and query logging do. With them in the core and every other app deleted, nothing uses the DNS app system, so it goes in phase 9.
- **PorterDNS replaces the Technitium container on core.home** once phase 9 is done. The cutover and how production's config moves over get planned then.
- **Upstream's per-section permissions stay.** In the new API, as in the old, users and groups get view, modify, and delete on each section, plus grants per zone. A token carries its own permission set, checked at each use against its maker's current permissions, so it never exceeds them.
- **The Prometheus metrics endpoint moves to `/api/v1/metrics`** with the same metric names and format. Boss changes the scrape path in core-services when PorterDNS replaces production, since production runs Technitium, which has no `/api/v1/metrics`, until then.
- **The old editor's automatic PTR option stays.** Adding or changing an A or AAAA record with `ptr: true` writes its PTR record, making the reverse zone when none covers the address, as the old API does. [docs/api.md](docs/api.md#zones) has the permission rule.
- **The API's other settled decisions** (rule precedence, the query log's domain filter, undo, HTTPS-only sign-in, and device vendor) are in [docs/api.md](docs/api.md#settled-decisions).
- **The work runs from this plan and short design docs** in `docs/`, one phase at a time, without the SDEV workflow.

## Phases

`DnsServerCore.Tests` pins the behavior the server had before any rewrite: config compatibility with upstream 15.6.2 files, blocking decisions, queries end to end, zones and DHCP, and auth and sessions. Each phase keeps `dotnet test --solution DnsServer.sln` passing, changes a test only where the phase changes that behavior on purpose, and tests the new API as it builds it. Each phase also closes the coverage gaps listed under it before changing that code. Line coverage before the rewrite was 33% of DnsServerCore. The old API and console have the least (11%), and since phase 9 deletes them, they need no tests. Tests build no certificates with private keys (see AGENTS.md), so DoT, DoH, and DoQ are tested only where a key-less setup works.

5. **Device registry and DHCP.** Blocking rules and query counts are per device, so devices come first. MAC from ARP and DHCP leases, names from leases, reverse DNS, or the console, last seen. Then build the Clients, device, and DHCP pages: leases, reservations made from a lease or a device, and the full scope editor. Also fix the full-pool defect the test `ClientTurnedAwayFromAFullPool_GetsNoOfferOnceAnAddressFrees_RecordsCurrentBehavior` pins: `Scope.GetOfferAsync` leaves a placeholder offer for a client it turned away, so that client gets no offer for 60 seconds after an address frees.
   - Device vendor from the five IEEE registries (MA-L, MA-M, MA-S, IAB, CID), matched by longest prefix, with a bundled snapshot, a scheduled and manual refresh, and checks before a download replaces the table, as [docs/api.md](docs/api.md#devices) describes. "Randomized MAC" means the locally administered bit is set and no registry row matches.
   - Coverage gaps to close first: DHCP message handling through the server (`DhcpServer.ProcessDhcpMessageAsync` is untested, since activating a scope binds port 67), and the options no test sends, such as client FQDN, domain search, and parameter request list.
6. **Blocking in the core.** Lists with entry counts, hit counts, and last update, plus presets for well-known lists. Groups and each device's group membership, and rules scoped to everyone, a group, or one device, with hit counts, including pattern rules and bulk import and export. A check-a-domain endpoint that returns a verdict and the matching rule for each group. How blocked queries are answered. A pause that covers all blocking, for the network or one device. Removing a list or changing its address deletes its cached download. Then build the Blocking page.
   - Don't carry over these defects, which the tests in `DnsServerCore.Tests/Blocking/` pin as current behavior. Update those tests when the new code fixes them. The app's Adblock parser keeps the line's case, so `||Ads.Example^` never matches. `||*.name^` is stored with the `*` label and never matches, in both parsers. `||^` blocks the root name, in both parsers. In a built-in allow list, an `@@||x^` line blocks `x`. The app throws on any request with a local end point when its config has no `localEndPointGroupMap`. The app's regex lists keep trailing whitespace in the pattern. From `EndToEnd/`: a blocked answer sets the RA flag to the opposite of the TXT blocking report setting, pausing blocking doesn't pause the app, and the built-in allowed zone overrides the app's blocks for every client.
7. **Query log and statistics in the core.** Each blocked query records the list and rule that matched. Add per-device and per-domain counts, answer-code counts, and a live stream. Statistics are kept in 15-minute buckets. Filters cover time, device, domain, result, type, answer code, and protocol. Also new: hiding device addresses in history (stored hashed), and shipping the server log to Loki. Then build the Queries page, the Overview, and the Logging section of Settings.
   - Coverage gaps to close first: statistics queries (`StatsManager` 27%, every per-period query untested) and query logging, since QueryLogsSqliteApp has no tests.
8. **Forwarders and the kept apps.** Each forwarder gets its own protocol and a health check, with presets for well-known resolvers, and an explicit switch to resolve from the root servers instead. AdvancedForwardingApp's rules, forwarders chosen per domain and by the client's network, become part of this. Then build the Forwarders section of Settings.
   - AutoPtrApp and DnsRebindingProtectionApp move into the core with their own settings. AutoPtr makes up PTR answers from the address, turned on today by an APP record in a reverse zone, so zone files holding those APP records (production's may) must still load and answer the same. Rebinding protection drops answers that point into private networks for names outside the private domains. Test each against the app's current behavior before porting it.
   - Coverage gaps to close first: conditional forwarding (`ConditionalForwarderResolveAsync` and both forwarder resolve paths are untested), and resolution from the root servers. The root hints come from `named.root` beside the library and are always queried on port 53, so a fake root can't be set up without a production change.
9. **Remove what the new design replaced.** The old API, the old console (`DnsServerCore/www/`), `APIDOCS.md`, the built-in blocking (`BlockedZoneManager`, `BlockListZoneManager`, `AllowedZoneManager`), the five remaining app projects, and the DNS app system: its manager, the apps API and the System page's apps tab, and the app interfaces. Add the old API, the old console, `APIDOCS.md`, and the app system to the skip list in UPSTREAM.md. Don't skip-list the built-in blocking or the five apps: their upstream security fixes still apply, ported by hand into the core code. Removing the old API removes `/api/dashboard/metrics/text`, so Grafana's scrape moves to `/api/v1/metrics` in the same cutover that puts PorterDNS in production.
