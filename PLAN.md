# Customization plan

What PorterDNS changes from upstream Technitium. This is a worklist: delete an item once it lands on main, and record removed features in the skip list in [UPSTREAM.md](UPSTREAM.md), except features that move into the core.

The goal is a pared-down server for one home network, with an HTTP API and web UI built for how it's used. Only upstream security fixes get ported, so changes here can restructure or rewrite upstream code wherever that serves the goal.

What's left is under [Open](#open).

## Contents

- [What stays](#what-stays)
- [Decisions](#decisions)
- [Open](#open)

## What stays

- `TechnitiumLibrary/` stays close to upstream. Every local change is listed in UPSTREAM.md.
- The DNS engine in `DnsServerCore/Dns/`: resolver, cache, zones, DNSSEC, transports. It changes where blocking, query logging, and device tracking hook into it, plus the forwarder and statistics work.
- DHCP (`DnsServerCore/Dhcp/`), with full scope, lease, and reservation management in the web UI.
- Primary, secondary, stub, and forwarder zones.
- Sign-in through OIDC single sign-on to Keycloak, which upstream already supports, plus a local admin account for when Keycloak is down.
- What the DNS apps AdvancedForwardingApp, AutoPtrApp, and DnsRebindingProtectionApp did, moved into the core.

## Decisions

Settled by Boss.

- **The API and web UI are redesigned, not extended.** The HTTP API under `/api/v1` and the web UI at `/` replaced upstream's API, its console, and `APIDOCS.md`, which are deleted.
- **The web UI is plain JavaScript with no build step**: ES modules and hand-written CSS, no framework, no bundler, no third-party packages. [mockups/console/](mockups/console/) sets the design.
- **Blocking is in the core.** AdvancedBlockingApp's model (groups, per-device mapping, block lists, allowed and blocked domains, regex rules, adblock format) is a server feature with its own API. Upstream's built-in blocking and its separate Allowed and Blocked lists are deleted.
- **Query logging is in the core.** SQLite logging is built in, and QueryLogsSqliteApp is deleted.
- **Porter's data lives in SQLite.** `porter.db` in the config folder holds everything the server keeps: settings, users, groups, sessions and tokens, zones with their records and DNSSEC keys, DHCP scopes, leases, and declined addresses, devices, the downloaded vendor registry, and the certificates Porter makes or is given. `history.db` beside it holds the query log and statistics, so it can grow or be wiped without touching the rest. The server log stays daily text files.
- **Data access uses `jmw.database.sqlite`** (`JMW.Database.Sqlite.*` and `JMW.Migrations.Sqlite` from the walljmdotcom package feed): typed commands from `.sql` files, `STRICT` tables, migrations embedded in the assembly, and generated validators that test every command against the migrated schema. A bug in it that blocks this work gets fixed there.
- **Upstream's file formats are import-only.** On first start with an upstream config folder, Porter imports its files into `porter.db` and `history.db` once and moves them aside, except the downloaded block lists, the apps folder, and certificate files, which stay where they are. Porter never writes them.
- **A backup is the two database files**, as [docs/api.md](docs/api.md#settings) describes. A restore checks the upload, stages it in the config folder beside the live files, and swaps it in on a restart of the whole service. The parts are `porter` and optional `history`, with no restore of zones or DHCP alone. Downloading or restoring `porter.db`, which holds password hashes, sessions, and keys, needs `settings: delete` and `administration: delete` together. A restore takes a zip of at most 1 GiB, which a long query history may pass; the limit is Boss's to raise.
- **Devices are identified by MAC from the host's ARP table**, named from reverse DNS until renamed in the web UI. Porter runs with host networking on the main segment, so ARP sees its devices; devices behind another router show by IP only. DHCP leases add MACs and names when Porter runs DHCP.
- **The Advanced Blocking app's groups import as Porter groups.** The group mapped to a catch-all network becomes Everyone, and the others import with no devices, since Porter puts a device in a group, not a network. Production's app maps only the catch-all, so nothing is lost.
- **The lists of top names come from the query rows**, so they go back only as far as query history is kept. QueryLogsSqliteApp's stored queries aren't imported, only upstream's older statistics are.
- **The kept apps are in the core.** AdvancedForwardingApp, AutoPtrApp, and DnsRebindingProtectionApp are server features with their own API and web UI settings, as blocking and query logging are. The DNS app system and every app project are deleted.
- **Forwarding rules differ from the app's in two ways:** the app's proxy per forwarder isn't carried over, and a rule that is turned off no longer shadows wider rules, where a turned-off group in the app did.
- **Upstream's per-section permissions stay.** Users and groups get view, modify, and delete on each section, plus grants per zone. A token carries its own permission set, checked at each use against its maker's current permissions, so it never exceeds them.
- **The Prometheus metrics endpoint is `/api/v1/metrics`**, with upstream's metric names, format, and meaning. Production runs Technitium, which has no `/api/v1/metrics`, so a scrape of PorterDNS uses the new path.
- **Upstream's automatic PTR option stays.** Adding or changing an A or AAAA record with `ptr: true` writes its PTR record, making the reverse zone when none covers the address. [docs/api.md](docs/api.md#zones) has the permission rule.
- **The API's other settled decisions** (rule precedence, the query log's domain filter, undo, HTTPS-only sign-in, and device vendor) are in [docs/api.md](docs/api.md#settled-decisions).
- **The analyzers run only in the analysis build** (`-p:Analyze=true`), which makes every warning an error, since they take a clean Release build from about 11 s to about 47 s. They cover every project outside `TechnitiumLibrary/`, with the code style rules `.editorconfig` turns on by name. Most style rules stay off because they would restyle upstream's code for no gain. Roslynator isn't used.
- **Replacing the Technitium container on core.home isn't part of this plan.** [docs/cutover.md](docs/cutover.md) keeps the notes on what production runs and what a cutover would need.
- **The work runs from this plan and short design docs** in `docs/`, without the SDEV workflow. Performance work is tracked in [perf.md](perf.md).

## Open

- The device pages have no charts of their own.
- The web UI has no view of a DHCP scope's declined addresses or of the vendor registry's refresh.
- Resolution from the root servers is untested. The root hints come from `named.root` beside the library and are always queried on port 53, so a fake root can't be set up without a production change.
- Four zone paths are untested because each needs port 53, a signed chain from the real root, or hours of real time: a NOTIFY reaching a listening secondary (only the failed attempt is tested), a stub zone refreshing through its own timer and answering with a referral, automatic KSK activation once the parent publishes a DS, and revoking and removing a retired KSK.
- DoT, DoH, and DoQ are tested only where a setup without a private key works, since tests build no certificates with private keys (AGENTS.md).
