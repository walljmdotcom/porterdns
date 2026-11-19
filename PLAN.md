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
- **Upstream's per-section permissions stay.** In the new API, as in the old, users and groups get view, modify, and delete on each section, plus grants per zone. A token carries its own permission set, checked at each use against its maker's current permissions, so it never exceeds them.
- **The Prometheus metrics endpoint moves to `/api/v1/metrics`** with the same metric names and format. Boss changes the scrape path in core-services, and that change reaches production before phase 9 does.
- **The API's other settled decisions** (rule precedence, the query log's domain filter, undo, HTTPS-only sign-in, and device vendor) are in [docs/api.md](docs/api.md#settled-decisions).
- **The work runs from this plan and short design docs** in `docs/`, one phase at a time, without the SDEV workflow.

## Phases

`DnsServerCore.Tests` pins the behavior the server had before any rewrite: config compatibility with upstream 15.6.2 files, blocking decisions, queries end to end, zones and DHCP, and auth and sessions. Each phase keeps `dotnet test --solution DnsServer.sln` passing, changes a test only where the phase changes that behavior on purpose, and tests the new API as it builds it. Each phase also closes the coverage gaps listed under it before changing that code. Line coverage before the rewrite was 33% of DnsServerCore. The old API and console have the least (11%), and since phase 9 deletes them, they need no tests. Tests build no certificates with private keys (see AGENTS.md), so DoT, DoH, and DoQ are tested only where a key-less setup works.

4. **New API foundation and console shell.** The prefix, auth, error format, and JSON conventions from [docs/api.md](docs/api.md), which also lists each later phase's endpoints, plus the console shell (navigation, command palette, theme, toasts, user menu) and the login page with Keycloak and the local admin. Carry over the Prometheus metrics endpoint. New engine work in this phase: API tokens with their own permission set, capped at their maker's current permissions, instead of their maker's full permissions, one idle sign-out timeout for everyone, and the console's old address staying up for 2 minutes after its address changes. Then the pages the engine already supports:
   - **Zones**, the full editor: per-type record fields, records turned on and off, comments, expiry, zone options (query access, zone transfer, notify, dynamic updates), DNSSEC signing and keys, zone file edit, import, export, clone, convert, and delete.
   - **Settings**, every section in the mockup except Forwarders (phase 8) and Logging (phase 7): recursion, cache, server, encrypted DNS, rate limiting, TSIG keys, the web console, sign-in, and backup and restore with parts to include. Low-level tuning stays API-only.
   - **Look up**: the DNS client against any server and protocol, plus browsing and clearing the cache by name.
   - **System**: app settings, install and uninstall from a zip, API tokens, sessions, the server log, and version info.
   - **Users and permissions**, a page the mockup lacks: local users, groups and their members, grants per section, and grants per zone.
   - Don't carry over these behaviors, which tests named `_RecordsCurrentBehavior` pin; update those tests as the new code fixes them. Changing a password leaves the user's other sessions signed in; end them. Converting a forwarder zone to primary keeps its placeholder SOA (responsible person "invalid", TTL 0); write a real one. Converting a zone resets its options, so a disabled zone comes back enabled; keep them. A cloned zone keeps the source's SOA responsible person and drops its query access; copy both or say why not. Imported zone-file comments keep the space after `;`; trim it.
   - Coverage gaps that remain, since each needs port 53, a signed chain from the real root, or hours of real time: a NOTIFY reaching a listening secondary (only the failed attempt is tested), a stub zone refreshing through its own timer and answering with a referral, automatic KSK activation once the parent publishes a DS, and revoking and removing a retired KSK.
   - Change two sign-in behaviors the `Auth/` tests pin, as Boss decided, and update those tests. A TOTP code works once, and only within one 30-second step of now (it was reusable, within five minutes). When sign-up is limited to mapped users, a returning SSO user with no mapped group is refused, as a new one is (they signed in with only the Everyone group).
5. **Device registry and DHCP.** Blocking rules and query counts are per device, so devices come first. MAC from ARP and DHCP leases, names from leases, reverse DNS, or the console, last seen. Then build the Clients, device, and DHCP pages: leases, reservations made from a lease or a device, and the full scope editor. Also fix the full-pool defect the test `ClientTurnedAwayFromAFullPool_GetsNoOfferOnceAnAddressFrees_RecordsCurrentBehavior` pins: `Scope.GetOfferAsync` leaves a placeholder offer for a client it turned away, so that client gets no offer for 60 seconds after an address frees.
   - Device vendor from the five IEEE registries (MA-L, MA-M, MA-S, IAB, CID), matched by longest prefix, with a bundled snapshot, a scheduled and manual refresh, and checks before a download replaces the table, as [docs/api.md](docs/api.md#devices) describes. "Randomized MAC" means the locally administered bit is set and no registry row matches.
   - Coverage gaps to close first: DHCP message handling through the server (`DhcpServer.ProcessDhcpMessageAsync` is untested, since activating a scope binds port 67), and the options no test sends, such as client FQDN, domain search, and parameter request list.
6. **Blocking in the core.** Lists with entry counts, hit counts, and last update, plus presets for well-known lists. Groups and each device's group membership, and rules scoped to everyone, a group, or one device, with hit counts, including pattern rules and bulk import and export. A check-a-domain endpoint that returns a verdict and the matching rule for each group. How blocked queries are answered. A pause that covers all blocking, for the network or one device. Removing a list or changing its address deletes its cached download. Then build the Blocking page.
   - Don't carry over these defects, which the tests in `DnsServerCore.Tests/Blocking/` pin as current behavior. Update those tests when the new code fixes them. The app's Adblock parser keeps the line's case, so `||Ads.Example^` never matches. `||*.name^` is stored with the `*` label and never matches, in both parsers. `||^` blocks the root name, in both parsers. In a built-in allow list, an `@@||x^` line blocks `x`. The app throws on any request with a local end point when its config has no `localEndPointGroupMap`. The app's regex lists keep trailing whitespace in the pattern. From `EndToEnd/`: a blocked answer sets the RA flag to the opposite of the TXT blocking report setting, pausing blocking doesn't pause the app, and the built-in allowed zone overrides the app's blocks for every client.
7. **Query log and statistics in the core.** Each blocked query records the list and rule that matched. Add per-device and per-domain counts, answer-code counts, and a live stream. Statistics are kept in 15-minute buckets. Filters cover time, device, domain, result, type, answer code, and protocol. Also new: hiding device addresses in history (stored hashed), and shipping the server log to Loki. Then build the Queries page, the Overview, and the Logging section of Settings.
   - Coverage gaps to close first: statistics queries (`StatsManager` 27%, every per-period query untested) and query logging, since QueryLogsSqliteApp has no tests.
8. **Forwarders.** Each forwarder gets its own protocol and a health check, with presets for well-known resolvers, and an explicit switch to resolve from the root servers instead. Then build the Forwarders section of Settings.
   - Coverage gaps to close first: conditional forwarding (`ConditionalForwarderResolveAsync` and both forwarder resolve paths are untested), and resolution from the root servers. The root hints come from `named.root` beside the library and are always queried on port 53, so a fake root can't be set up without a production change.
9. **Remove what the new design replaced.** The old API, the old console (`DnsServerCore/www/`), `APIDOCS.md`, the built-in blocking (`BlockedZoneManager`, `BlockListZoneManager`, `AllowedZoneManager`), AdvancedBlockingApp, and QueryLogsSqliteApp. Add the old API, the old console, and `APIDOCS.md` to the skip list in UPSTREAM.md. Don't skip-list the built-in blocking, AdvancedBlockingApp, or QueryLogsSqliteApp: their upstream security fixes still apply, ported by hand into the core code. Removing the old API removes `/api/dashboard/metrics/text`, so this phase ships to production only after Boss has moved Grafana's scrape to `/api/v1/metrics`.

## Open questions

- **Deploying the remaining apps.** With the store gone, the three kept apps need another way onto the server: bundle them in the image and install them on first start, or keep manual zip upload.
- **Unbuilt apps under `Apps/`.** The 22 projects outside the solution don't build. Delete them, or keep them as reference.
- **Where Porter runs on the network.** ARP only sees devices on the same network segment, so a container needs host networking for MAC discovery, and devices behind another router show up by IP only. If Porter takes over DHCP, leases cover this instead.
- **Replacing production.** Whether PorterDNS eventually replaces the Technitium container on core.home, and how its config moves over. PorterDNS reads only the split config format that Technitium v14 and later write, which production on v15.6.2 already uses.
