# Customization plan

What PorterDNS changes from upstream Technitium, and in what order. This is a worklist: delete an item once it lands on main, and record removed features in the skip list in [UPSTREAM.md](UPSTREAM.md) so later ports ignore them.

The goal is a pared-down server for one home network that stays cheap to port upstream security fixes into. Every change keeps its diff to upstream files as small as it can.

## Contents

- [Kept as is](#kept-as-is)
- [Removals](#removals)
- [Blocking in the core](#blocking-in-the-core)
- [Web console](#web-console)
- [Open questions](#open-questions)

## Kept as is

- DHCP (`DnsServerCore/Dhcp/`, `WebServiceDhcpApi.cs`, `dhcp.js`). Unused today, kept for later.
- Secondary and stub zones, alongside primary zones.
- Sign-in through OIDC single sign-on to Keycloak, which upstream already supports (`DnsWebService.cs`, `Auth/AuthManager.cs`).
- The DNS apps AdvancedForwardingApp, AutoPtrApp, DnsRebindingProtectionApp, and QueryLogsSqliteApp, built from source in the solution. AdvancedBlockingApp is in the solution until it moves into the core.

## Removals

Each one is its own change: code, API endpoints, console JS and HTML, then a clean build and publish per [AGENTS.md](AGENTS.md).

1. **LDAP sign-in.** `Auth/LdapAuthProvider.cs`, the two `LdapAuth*Exception` files, and the LDAP paths in `AuthManager.cs`, `User.cs`, `WebServiceAuthApi.cs`, `DnsWebService.cs`, `auth.js`, `main.js`, and `index.html`.
2. **Clustering and catalog zones, together.** `ClusterManager` builds on catalog zones, so neither can go first alone. `DnsServerCore/Cluster/`, `WebServiceClusterApi.cs`, `cluster.js`, the `CatalogZone`, `CatalogSubDomainZone`, `SecondaryCatalogZone`, and `SecondaryCatalogSubDomainZone` types under `Dns/Zones/`, and their console views.
3. **App store and app auto-update.** The store fetch in `WebServiceAppsApi.cs`, the update check, and the store view in `apps.js`. Installing an app from a local zip stays until the question below on app deployment is settled.
4. **Pre-v42 config readers.** `DnsWebServiceLegacy.cs` reads config versions 2 through 42. Before deleting it, confirm the config PorterDNS will first load was already written in the current format, or that config would fail to load.

## Blocking in the core

Advanced Blocking becomes a first-class server feature instead of an `IDnsRequestBlockingHandler` app, and the built-in blocking it replaces goes away.

1. Move the AdvancedBlockingApp logic into `DnsServerCore`, keeping its groups, per-client mapping, allow and block lists, regex lists, and adblock list support. Add tests with this move, since it is new code that upstream ports will not touch.
2. **Block list management in the console**, Pi-hole style: add, remove, enable, and disable list URLs, and edit allowed and blocked domains in the UI. This replaces hand-editing `allowlist.txt` and `blocklist.txt`.
3. **Why a domain was blocked.** Each blocked query records which list or rule matched, and the query log and console show it.
4. Remove the built-in blocking: `BlockedZoneManager`, `BlockListZoneManager`, `AllowedZoneManager`, their settings and API endpoints, and their console views. This lands after step 1 so blocking never goes missing on main.
5. Remove AdvancedBlockingApp from `Apps/` and the solution.

## Web console

Improve the existing console in place. No rewrite. Specific changes get listed here as they are decided. Until then, console work lands as part of the removals and blocking items above.

## Open questions

- **Deploying the remaining apps.** With the store gone, the four kept apps need another way onto the server: bundle them in the image and install them on first start, or keep manual zip upload.
- **Unbuilt apps under `Apps/`.** The 22 projects outside the solution don't build. Delete them, or keep them as reference for upstream ports.
- **Replacing production.** Whether PorterDNS eventually replaces the Technitium container on core.home, and how its config moves over. Removal 4 depends on the answer.
