# Handoff: phase 1, test project and config-compatibility fixtures

Stopped early on the coordinator's instruction. No processes, containers, or worktrees are running or left behind. Nothing was staged or committed.

## Done

Read AGENTS.md, PLAN.md, UPSTREAM.md, and the load and save code for every config file in scope. The only repo files are this handoff and the untested scripts in `tools/fixtures/`.

The script runs the `technitium/dns-server:15.6.2` image. `git diff --stat v15.6.2 fork-point` shows only CHANGELOG.md, so the image is the same code as the `fork-point` tag and can stand in for a fork-point build, including for the catalog and secondary forwarder zone files.

The script uses the upstream Advanced Blocking app v11.2.1 (the version `Apps/apps2.json` at fork-point lists for server 15.5.1+), and downloads it from `https://download.technitium.com/dns/apps/AdvancedBlockingApp-v11.2.1.zip` into `$PORTERFX_DIR/download/` on first run. PorterDNS's `Apps/AdvancedBlockingApp` source is unchanged from fork-point apart from the csproj and README.

## Half-done

The fixture generation script is written but has never run: `tools/fixtures/generate.sh`, with the app config it uploads at `tools/fixtures/advanced-blocking.json`. Expect a debugging pass on its first run (API parameter names were taken from the fork-point APIDOCS.md, not tested). Output goes to `$PORTERFX_DIR/out/`, which defaults to `/tmp/porterfx/out/`. It needs Docker, curl, jq, and python3.

No test project, no test code, no AGENTS.md edit yet.

## How the script generates fixtures

Two upstream containers, no external network. `porterfx-src` runs with `--network none`; `porterfx-main` runs with `--network container:porterfx-src`, so they share one loopback-only network namespace and no host port is published. Every API call is `docker exec <container> curl -X POST http://127.0.0.1:<port>/api/...` with `--data-urlencode` form fields and `Authorization: Bearer <token>`, checked for `"status":"ok"` with jq.

Source server: env `DNS_SERVER_DOMAIN=src.porter.test`, `DNS_SERVER_ADMIN_PASSWORD=fixture-src-password`, `DNS_SERVER_RECURSION=Deny`. `settings/set` moves it to DNS `127.0.0.1:15353` and web `127.0.0.1:15381`, freeing 53 and 5380 for the main server. It hosts primary `secondary.porter.test` (A, TXT, zoneTransfer=Allow), primary `stub.porter.test` (extra NS with glue), and forwarder `secfwd.porter.test` (zoneTransfer=Allow), as transfer sources.

Main server: env `DNS_SERVER_DOMAIN=porter-fixture.test`, `DNS_SERVER_ADMIN_PASSWORD=fixture-admin-password`, `DNS_SERVER_RECURSION=Deny`. The script copies `/etc/dns` right after first start to `out/first-start-raw` (upstream defaults, update check and app auto-update both true), then sets non-default values for nearly every `settings/set` field (TTL defaults, SOA, zone transfer and notify networks, update check and app auto-update off, IPv6 mode, socket pool, ECS, QPM limits, timeouts, proxy protocols and ports, TSIG keys `porter-xfr` and `porter-update`, recursion Deny with an ACL, resolver, cache, built-in blocking with custom addresses, SOCKS5 proxy, two TLS forwarders, logging to `porter-logs` with 45 days, local time, no stack trace, stats 90 days).

Auth: group `Home Admins`; local user `alice` (Home Admins and DNS Administrators, 7200 s timeout, 2FA enabled by computing the TOTP on the host with python3 from `user/2fa/init`'s `secret`); local user `bob` disabled; SSO enabled with made-up authority, client id, secret, and group map; SSO user `carol`; Dashboard permissions for groups and `bob`; API tokens `fixture-admin-token` and `fixture-alice-token`. Login sessions are logged out at the end so only API tokens remain, because login sessions expire after the user's timeout and would make auth.config tests time-dependent.

Zones on main: primary `primary.porter.test` with A, AAAA, CNAME, MX, TXT, split TXT, SRV, CAA, NS delegation with glue, DS, SSHFP, TLSA, HTTPS, SVCB, URI, NAPTR, DNAME, ANAME, RP, unknown TYPE65400, a record with comments, a record with a five-year expiry TTL, a disabled record, and options for query access ACL, zone transfer ACL plus TSIG key, notify, update ACL, and update security policies; PTR records with auto-created reverse zones; `signed.porter.test` signed ECDSA P256 with NSEC3 (no certificate needed); `disabled.porter.test`; secondary `secondary.porter.test` and stub `stub.porter.test` from `127.0.0.1:15353`; forwarder `forward.porter.test` with an extra FWD record over TLS and an override A record; catalog `catalog.porter.test` with member primary `member.porter.test`; secondary forwarder `secfwd.porter.test`. The catalog, member, and secondary forwarder zone files are copied to `out/catalog-zone/zones/` and `out/secondary-forwarder-zone/zones/`, then deleted from main so main's auth.config doesn't reference them.

DHCP: scope `Home` (left disabled; no interface in the container) with every `dhcp/scopes/set` option, two reservations through `reservedLeases`, and a third through `addReservedLease`.

Advanced Blocking: install the downloaded zip through `apps/install` (multipart `file=@`), then `apps/config/set` with `config@advanced-blocking.json`: two groups (`home` answers NXDOMAIN, `kids` answers custom addresses), network map with a /25 for kids inside a /24 for home, a local end point map, allowed and blocked domains, regex, a block list URL in object form, regex lists, and adblock URLs, all under `lists.porter.test`. Upstream writes the posted text verbatim; the console log (`out/main-console.log`) should show "loaded all zones successfully for group" for both groups as proof the 15.6.2 app parsed it.

Last, `settings/set` moves main to DNS `127.0.0.1:15354` and web `127.0.0.1:15380` with web service options (HTTP/3 flag, unix socket path, reverse proxy ACL, real IP header, CSP header). Then `docker stop -t 30` (the server saves pending config on shutdown), `docker cp porterfx-main:/etc/dns out/main-raw`, stop src. Remove both containers afterward with `docker rm porterfx-main porterfx-src`; the script doesn't.

## Traps found in the code

`DnsServer.WriteConfigTo` writes `false, false` for the removed update-check and app auto-update flags, but upstream's defaults are `true, true`. A dns.config with upstream defaults therefore does not round-trip byte-identical: those two bytes change. The script turns both off in the main fixture so the byte test can pass; the `first-start-raw` copy pins the two-byte difference. Report this to Boss rather than calling it a defect.

`webservice.config` with `webServiceUseSelfSignedTlsCertificate=true` makes `DnsWebService.ReadConfigFrom` call `CheckAndLoadSelfSignedCertificate`, which runs `CreateSelfSigned`. That violates the macOS certificate rule. Keep that flag false and leave both TLS certificate paths empty in every fixture.

`DnsServer.ReadConfigFrom` sets process-wide statics: `DnsClientConnection.IPv4SourceAddresses`, `IPv6SourceAddresses`, and `UdpClientConnection.SocketPoolExcludedPorts`. Tests that load dns.config must save and restore these, and run in a non-parallel xUnit collection, or they leak into later end-to-end tests. The script leaves source addresses empty for this reason.

`DnsServer.LoadConfigFile` and `LogManager`'s loader swallow exceptions and only log, so a test must assert loaded values, not just "no exception". `DnsWebService.LoadConfigFile` is private; `LoadConfig(Stream)` is public but saves to the config folder. `AuthManager`, `User`, `Group`, `UserSession`, `Permission`, `ApexZone`, `PrimaryZone` are internal, so DnsServerCore.csproj needs `<InternalsVisibleTo Include="DnsServerCore.Tests" />`.

Construct `DnsServer` with `serverDomain: "porter-fixture.test"` so `ReadConfigFrom`'s `ServerDomain` assignment is a no-op; otherwise it triggers `AuthZoneManager.TriggerUpdateServerDomain` on a thread-pool thread, which can rewrite primary zone SOA and NS records mid-test.

Narrowest loaders: `AuthManager(string configFolder, LogManager log)` loads auth.config in its constructor; `LogManager(bool isPortableApp, string configFolder)` loads log.config; `new Scope(Stream, LogManager, DhcpServer)` plus `scope.WriteTo(Stream)` for scopes (no need to start DhcpServer); `AuthZoneManager.LoadAllZoneFiles()` then `WriteZoneTo(name, stream)` for zones, which catches per-file failures, so catalog and secondary forwarder files fail alone with "DNS zone type not supported." The ConcurrentDictionary write order in auth.config may differ between processes; check empirically before asserting auth.config bytes.

Zone format: PorterDNS writes the removed catalog fields as `""`/false via `BinaryWriter.Write(string)`, which is byte-identical to upstream's short string only for empty or <128-byte strings. A catalog member zone loses its catalog name on save, so its bytes will differ from upstream by design.

Advanced Blocking tests: the app exposes no config getters, so assert through `IsAllowedAsync` and `ProcessRequestAsync` with a fake `IDnsServer` (client 192.168.77.130 lands in `kids`, 192.168.77.10 in `home`, by longest prefix). Before `InitializeAsync`, create an empty cache file for every list URL under `<ApplicationFolder>/blocklists/<lowercase hex SHA-256 of the URL's AbsoluteUri>` so the app loads from disk and never downloads. The app rewrites dnsApp.config only when `localEndPointGroupMap`, `blockingAnswerTtl`, or `blockListUrlUpdateIntervalMinutes` is missing; the fixture has all three, so the file should stay byte-identical.

## Next steps

1. Run `bash tools/fixtures/generate.sh` and fix whatever API call fails first. Then `docker rm porterfx-main porterfx-src`.
2. Arrange the output under `DnsServerCore.Tests/Fixtures/15.6.2/`: main fixture (dns, webservice, auth, log config, `zones/`, `scopes/`, `apps/Advanced Blocking/dnsApp.config`), `first-start/` (from first-start-raw), `catalog-zone/`, `secondary-forwarder-zone/`, plus a short README on how they were made. Leave out stats, logs, cache, and any self-signed cert.
3. Create the xUnit project (v3 if it builds cleanly on .NET 10), `dotnet sln DnsServer.sln add <abs-path>`, reference projects through `$(RepoRoot)`, add InternalsVisibleTo, and write the tests per the task: load, assert set values, save and reload, byte-compare where the format is unchanged, skip with a reason where PorterDNS drops a value.
4. Update AGENTS.md's "Build and check a change" step to include `dotnet test`. Verify with the zero-warning build command and `dotnet test DnsServer.sln -c Release`.
