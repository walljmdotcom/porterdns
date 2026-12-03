# Upstream security fixes

PorterDNS is a hard fork of two GPL-3.0 repos. Nothing is merged from either. Only security fixes are ported, by hand, so history stays linear. Features, refactors, and ordinary bug fixes upstream are ignored, and PorterDNS code is free to diverge as far as it needs to.

## Contents

- [Checked through](#checked-through)
- [Finding security fixes](#finding-security-fixes)
- [Porting a fix](#porting-a-fix)
- [Skip list](#skip-list)
- [Local changes to TechnitiumLibrary](#local-changes-to-technitiumlibrary)

## Checked through

| Upstream | Remote | Checked through |
|---|---|---|
| [DnsServer](https://github.com/TechnitiumSoftware/DnsServer) | `upstream` | v15.6.2, plus the changelog commit after it (`c11fec68`) |
| [TechnitiumLibrary](https://github.com/TechnitiumSoftware/TechnitiumLibrary) | `library-upstream` | `4a5a530a` (master, 2026-10-17), the build v15.6.2 shipped with |

"Checked through" is the last upstream point whose changes have been reviewed for security fixes, with every fix that applies already ported. Move it forward once a release has been reviewed, in the same commit as the last fix, or alone if none applied. Move `UpstreamCheckedThrough` in `DnsServerCore/DnsServerCore.csproj` with it, since `GET /api/v1/system` reports that value and the web UI's System page shows it.

Some library fixes were ported from upstream's develop branch before a release carried them: `11faf30d`, `41ce10e7` with `b11b203f`, and `4145b5e2` with `991fe41a` (see the local changes below). The next review finds them already applied.

The tag `fork-point` marks `c11fec68`, the last upstream DnsServer commit before PorterDNS diverged. It never moves: `git diff fork-point main` shows everything PorterDNS has changed, and `git log fork-point..upstream/master` lists every upstream commit since the fork.

## Finding security fixes

Review one upstream DnsServer release at a time, together with the library commit it shipped with. Upstream bumps the library's assembly version in a commit titled "assembly version updated for release" shortly before each server release.

```
git fetch upstream --tags
git fetch library-upstream
git log --oneline <checked-sha>..<new-tag>
git log --oneline <checked-library-sha>..<new-library-sha>
```

The first lists DnsServer commits, the second TechnitiumLibrary commits. Both checked SHAs come from the table above; for DnsServer that's `c11fec68` until the table first moves. Read the release's entry in upstream's `CHANGELOG.md`, then any commit whose message or diff touches parsing of untrusted input, authentication, sessions, access control, zone transfer, DNSSEC validation, cache poisoning, amplification, or denial of service. When in doubt about whether a change is a security fix, treat it as one and ask Boss.

Ignore everything else, including fixes for bugs PorterDNS doesn't hit.

## Porting a fix

**DnsServer.** Upstream commits each touch one file and often mix a fix with unrelated changes, and PorterDNS files diverge freely, so cherry-picks rarely apply. Read the fix with `git show <commit>` and port the fix itself by hand into wherever that code lives now. Leave anything in the commit that isn't the fix.

Auth is kept in `porter.db`, not `auth.config`. A fix to how upstream reads `auth.config` goes into the import readers (`AuthManager.ReadConfigFrom` and the `BinaryReader` constructors in `DnsServerCore/Auth/`), since nothing else reads the file. A fix to how upstream saves auth, or to what a saved session or grant holds, goes into `DnsServerCore/Auth/AuthManager.Storage.cs` and the auth tables, with a new migration when the schema changes. Fixes to sign-in, sessions, and permission checks port as any other server fix.

The server's settings are kept in `porter.db` too, not in `dns.config`, `webservice.config`, or `log.config`, and so are the certificate files those settings name and the self-signed certificate. A fix to how upstream reads one of those files goes into its import reader (`ReadConfigFrom` in `DnsServer`, `DnsWebService`, or `LogManager`), since nothing else reads the files. A fix to what a setting holds, or to its default on a first start, goes into the setting itself as any server fix does, plus its owner's capture and load (`DnsServerCore/Dns/DnsServer.Settings.cs`, `DnsServerCore/DnsWebService.Settings.cs`, or `LogManager`) and the `settings_*` tables, with a new migration when the schema changes. A fix to how a certificate file is opened goes into `DnsServerCore/Settings/StoredCertificate.cs`, which both the web UI and the encrypted DNS listeners use.

Zones are kept in `porter.db` too, not in the files under `zones/`. A fix to how upstream reads a zone file goes into the zone file reader (`AuthZoneManager.LoadZoneFrom`, the `AuthZoneInfo` and record info `BinaryReader` constructors, and `DnssecPrivateKey.ReadFrom`), which still reads the files once at import, and the snapshot a failed conversion or zone file upload puts back. A fix to how upstream saves a zone, or to what a zone, record, or DNSSEC key holds, goes into `DnsServerCore/ZoneStorage/StoredZone.cs` and the `zone*` tables, with a new migration when the schema changes. A fix that changes a zone goes through `AuthZoneManager`'s methods or `AuthZoneInfo`'s setters, which mark the zone with `SaveZoneSoon`; an API call's change is written before it answers by `SaveChangesFilter`, so the fix adds no save of its own.

DHCP scopes are kept in `porter.db` too, not in the files under `scopes/`. A fix to how upstream reads a scope file goes into the scope file reader (the `Stream` constructor of `Scope` and the `BinaryReader` constructor of `Lease`), which still reads the files once at import. A fix to how upstream saves a scope, or to what a scope or lease holds, goes into `DnsServerCore/Dhcp/Scope.Storage.cs` and the `dhcp_*` tables, with a new migration when the schema changes. An API call's change to a scope is written before it answers by `SaveChangesFilter`, which writes every scope, so an endpoint fix adds no save; a lease change DHCP makes itself is saved by the server's upkeep.

Statistics are kept in the 15-minute buckets in `history.db`, not in the files under `stats/`. A fix to how upstream reads a stat file goes into the stat file reader (the `BinaryReader` constructors of `HourlyStats` and `StatCounter` in `DnsServerCore/Statistics/StatFiles.cs`), which still reads the files once at import. Upstream's `StatsManager` is gone (see the skip list), and three of its jobs moved into Porter's code: the thread that hands each finished query on (`DnsServerCore/Dns/AnsweredQueryQueue.cs`), the per-client counts per minute the rate limit samples (`DnsServerCore/Dns/ClientQueryRates.cs`), and the totals since start the Prometheus metrics write (`DnsServerCore/History/QueryTotals.cs`). A fix to one of those ports by hand into that file.

The work of AdvancedForwardingApp, AutoPtrApp, and DnsRebindingProtectionApp is Porter's own code too, and the apps are deleted. A fix to AdvancedForwardingApp's matching goes into `DnsServerCore/Forwarding/ForwardingRules.cs`, one to DnsRebindingProtectionApp's filter into `DnsServerCore/Rebinding/RebindingProtection.cs`, and one to AutoPtrApp's answers into `DnsServerCore/Dns/AutoPtrAnswers.cs`. A fix to how an app read its config goes into that class's one-time import.

The query log is Porter's own code in `DnsServerCore/History/`, with its rows and the 15-minute counts in `history.db`. QueryLogsSqliteApp is deleted, so an upstream fix to that app doesn't apply as written: read what it closes and port it by hand into `QueryHistory.cs` for what is stored, or `Api/QueryEndpoints.cs` for how it is read and exported. A fix to how the engine reports a finished query lands where `StatsManager` hands each one on, since the history listens there (`DnsServer.QueryAnswered`).

Blocking is Porter's own code in `DnsServerCore/Blocking/`, with its lists, groups, and rules in `porter.db`. Upstream's built-in blocking (`AllowedZoneManager`, `BlockedZoneManager`, `BlockListZoneManager`) and AdvancedBlockingApp are deleted, so no upstream fix to either applies as written. Read what the fix closes and port it by hand: a list download or URL fix into `BlockingManager`'s download, a list parsing fix into `BlockingNames.cs` and `ParsedBlockList.cs`, a matching or precedence fix into `BlockingSnapshot.cs`, and a fix to how a blocked query is answered into `DnsServerCore/Dns/DnsServer.Blocking.cs`. A fix to how upstream reads `allowed.config`, `blocked.config`, `blocklist.config`, or the app's config goes into the one-time import, `BlockingImport.cs`.

**TechnitiumLibrary.** The vendored copy is kept close to upstream, so a library fix usually applies as its own commit's diff:

```
git show <commit> | git apply -3 --directory=TechnitiumLibrary
```

Apply only the commits that carry the fix, not the whole range. If a fix depends on an earlier library change PorterDNS doesn't have, port the smallest part of that change it needs. A conflict means the file has a local change; check the list below before resolving it.

## Skip list

Upstream fixes to these are skipped, because PorterDNS removed them or doesn't build them:

- The Windows service, tray app, and installer.
- LDAP sign-in.
- Clustering and catalog zones.
- Secondary forwarder zones.
- The app store and app auto-update.
- The server update check.
- Pre-v14 config migration.
- The 22 apps whose work PorterDNS dropped: every upstream app except AdvancedBlockingApp, AdvancedForwardingApp, AutoPtrApp, DnsRebindingProtectionApp, and QueryLogsSqliteApp, whose work moved into the core.
- The DNS app system: the app manager, the apps API, the app interfaces (`DnsServerCore.ApplicationCommon` keeps only `IDnsAppRecordRequestHandler` and `ParentZoneLookup`, which Porter's code still uses), and APP records of any class but `AutoPtr.App`.
- The old HTTP API (`/api/<area>/<verb>`), the web console it served (`DnsServerCore/www/`), and `APIDOCS.md`. A fix to what an old endpoint checked may still apply to the `/api/v1` endpoint that replaced it; read what it closes before skipping it.
- `StatsManager`'s own statistics: its per-minute counters and top lists, their storage and upkeep, the dashboard charts and top stats built from them, and the `DnsServerCore.HttpApi` project that held their `DashboardStats` model. The parts that moved into Porter's code are named above, under statistics.
- Six TechnitiumLibrary projects the server never referenced: `TechnitiumLibrary.Net.BitTorrent`, `TechnitiumLibrary.Net.Firewall`, `TechnitiumLibrary.Net.Mail`, `TechnitiumLibrary.Net.Tor`, `TechnitiumLibrary.Net.UPnP`, and `TechnitiumLibrary.Security.Cryptography`.

Add each feature here as its removal lands. A feature that moves into PorterDNS's own code, such as AdvancedBlockingApp moving into the core, doesn't go here: its upstream security fixes still apply and get ported by hand into the new code.

## Local changes to TechnitiumLibrary

List each change PorterDNS makes inside `TechnitiumLibrary/` here, with the file and the reason, since a later `git apply -3` will conflict with it.

- The six project folders on the skip list are deleted, since nothing referenced them. A library commit that also touches one of them fails to apply as a whole, so limit the diff to the folders that remain: `git show <commit> -- <folder>... | git apply -3 --directory=TechnitiumLibrary`.
- `TechnitiumLibrary.sln` no longer lists those six projects.
- `TechnitiumLibrary.Net/TechnitiumLibrary.Net.csproj` names no BouncyCastle version. The repo's `Directory.Packages.props` sets every package version, so a library commit that bumps BouncyCastle conflicts there: move the new version into `Directory.Packages.props` instead.
- `TechnitiumLibrary.Net/Dns/DnsDatagram.cs` has a `SetMetadata(DnsDatagramMetadata)` overload, so a cache hit and each client waiting on a shared resolution reuse one metadata object rather than allocating a copy. The query log reads the answer's source from it.
- `TechnitiumLibrary.Net/Dns/DnsClient.cs`, in `ResolveQueryAsync`, gives a response joined across a CNAME chain the first response's name server instead of none, so a forwarded answer reached through a CNAME still names its forwarder in the query log.
- `TechnitiumLibrary.Net/Dns/ClientConnection/HttpsClientConnection.cs`, in `QueryAsync`, sends a query once more when it fails with `HttpRequestError.ResponseEnded`. DoH servers such as Quad9 close idle and old connections, and a query that went out on one as it closed failed outright, which marked the forwarder down for a minute. `DohReconnectTests` covers it.
- `TechnitiumLibrary.Net/Dns/ResourceRecords/DnsResourceRecordData.cs` takes upstream develop's RDATA length check (`4145b5e2`, with `991fe41a`'s `DnsClientException`) but leaves an RDATA of RDLENGTH zero unparsed, as before. Upstream parses it anyway, which turns the RDLENGTH-zero typed records dynamic update sends into FORMERR. `RecordWireTests` and `DynamicUpdateTests` cover it.
- `TechnitiumLibrary.Security.OTP/AuthenticatorKeyUri.cs` has no `GetQRCodePngImage`, and `TechnitiumLibrary.Security.OTP.csproj` has no QRCoder reference. The web UI shows the setup secret as text, so nothing drew a QR code and the package was carried for nothing.
