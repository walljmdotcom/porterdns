# PorterDNS

PorterDNS is a personal hard fork of [Technitium DNS Server](https://github.com/TechnitiumSoftware/DnsServer), cut down and reshaped for one home network. It isn't released, packaged, or supported. If you want a DNS server to run yourself, use Technitium.

## Contents

- [What's different from upstream](#whats-different-from-upstream)
- [Status](#status)
- [Build and run](#build-and-run)
- [Docs](#docs)
- [License](#license)

## What's different from upstream

- Only upstream's security fixes are ported, by hand. Nothing else is merged, so the code diverges wherever that helps.
- The DNS engine stays: the recursive resolver, cache, authoritative zones (primary, secondary, stub, and forwarder), DNSSEC signing and validation, the encrypted DNS transports, and the DHCP server.
- Removed: the Windows service, tray app, and installer, LDAP sign-in, clustering and catalog zones, secondary forwarder zones, the app store and app auto-update, the server update check, pre-v14 config migration, and 22 of the 27 DNS apps.
- Data moves from upstream's config files into SQLite. `porter.db` in the config folder holds users, sessions, settings, certificates, zones, DHCP scopes and leases, devices, and the vendor registry, and `history.db` beside it holds the statistics and the query log. A first start on an upstream config folder imports its files once and moves them to `imported/` inside it.
- A new HTTP API under `/api/v1` and a new web console at `/console/` replace upstream's. The console is plain ES modules and hand-written CSS, with no build step and no packages.
- The DNS protocol library is vendored under `TechnitiumLibrary/` and kept close to upstream, so one solution builds everything.
- Namespaces, project names, and assembly names are still upstream's. "PorterDNS" is the repo and the branding.

## Status

Work in progress, and not in production yet. [PLAN.md](PLAN.md) has the decisions and the phases still to do.

Built so far: the `/api/v1` API for sign-in, users and permissions, tokens, metrics, zones and records, DNSSEC, DHCP, devices, blocking, the query log, statistics, lookup, and settings, and the console's Overview, Queries, Users, System, Look up, Settings, Zones, Clients, DHCP, and Blocking pages. Blocking and the query log run in the core: blocking's lists, groups, and rules are imported once from upstream's files, and every query is kept in `history.db` with what blocked it.

Forwarders each have their own protocol and a health check, and forwarding rules, rebinding protection, and made-up PTR answers, which upstream had as apps, are in the core.

Still to come: deleting the old API, the old console, and the DNS app system. Until that last step the old console and API still run beside the new ones.

## Build and run

PorterDNS needs the .NET 10 SDK, and a GitHub token for the private package feed the `JMW.*` packages come from. [build.md](build.md) has the details.

```
dotnet build DnsServer.sln -c Release
dotnet test --solution DnsServer.sln
dotnet publish DnsServerApp/DnsServerApp.csproj -c Release
```

Run the published `DnsServerApp` and open `http://localhost:5380/console/`. The `DNS_SERVER_*` variables in [DockerEnvironmentVariables.md](DockerEnvironmentVariables.md) set the first start's config.

## Docs

- [PLAN.md](PLAN.md): what the fork keeps, the settled decisions, and the remaining phases.
- [docs/api.md](docs/api.md): the design of the new API and console.
- [build.md](build.md): building, testing, publishing, and the Docker image.
- [UPSTREAM.md](UPSTREAM.md): how upstream security fixes are found and ported, and what is skipped.
- [AGENTS.md](AGENTS.md): conventions and workflows for changing the code.
- [APIDOCS.md](APIDOCS.md): upstream's old API, which the old console still uses.
- [SupportedRFCs.md](SupportedRFCs.md): the DNS RFCs the server implements.
- [mockups/console/](mockups/console/): the design target for the new console.

## License

GPL-3.0, the same as upstream. See [LICENSE](LICENSE). The DNS engine and protocol library are the work of Shreyas Zare and the Technitium contributors.
