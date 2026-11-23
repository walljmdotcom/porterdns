# PorterDNS

PorterDNS is Boss's personal hard fork of Technitium DNS Server, for use on his home network and never shipped to anyone. `TechnitiumLibrary/` is a vendored copy of upstream's DNS protocol library, kept close to upstream so security fixes apply as a diff. Everything else is the server, its old web console (`DnsServerCore/www/`) and the new one replacing it (`DnsServerCore/console/`), the DNS apps under `Apps/`, and the tests in `DnsServerCore.Tests/`. "PorterDNS" is the repo name and branding only: namespaces, project names, and assembly names stay upstream's.

## Common workflows

**Build and check a change.**

1. `dotnet build DnsServer.sln -c Release -nologo -v:minimal 2>&1 | grep -oE '(warning|error) [A-Z]+[0-9]+' | sort | uniq -c`
2. Expect no output. The solution builds with zero warnings, so any code that appears is new and yours.
3. `dotnet test --solution DnsServer.sln`, run from the repo root. `global.json` there switches `dotnet test` to Microsoft.Testing.Platform, and the .NET 10 SDK refuses the xUnit v3 project without it.
4. `dotnet publish DnsServerApp/DnsServerApp.csproj -c Release` when the change touches project files, content files, or references. Duplicate output files only fail at publish (NETSDK1152), never at build.

**Change a config file format.** The tests in `DnsServerCore.Tests/Config/` load config files that upstream Technitium 15.6.2 wrote. A failure there means the change breaks reading production's config. To rebuild the fixtures, run `tools/fixtures/generate-upstream.sh`, which needs Docker and network access. Once every import below has run, `DnsWebService.StartAsync` moves the imported files into `imported/` under the config folder (`Data/ImportedFiles.cs`), so an import-only format added here also goes in that file's list. The block list files, the apps folder, and certificate files stay where they are.

1. Files Porter still writes (the block list files): the test checks that saving one writes the same content back.
2. `auth.config` and `signin.config` are import-only. The first start with no auth data in `porter.db` imports them in one transaction, and they are never read or written after. Users, groups, grants, sessions, and sign-in settings live in `porter.db` (`Data/Migrations/Porter/0003_CreateAuth.sql`), so changing what auth keeps is "Change what Porter stores", not a file format change. `AuthConfigCompatibilityTests` checks the fixture imports with nothing lost: `AuthStore.Describe` of the imported data must equal that of the fixture read straight from the file. The upstream readers (`AuthManager.ReadConfigFrom` and the `BinaryReader` constructors of `User`, `Group`, `Permission`, and `UserSession`) stay for that import and for backup restore, and the writers only fill backup zips.
3. `dns.config`, `webservice.config`, and `log.config` are import-only too. The first start with no settings in `porter.db` imports all three in one transaction, taking the defaults and `DNS_SERVER_*` variables for any that's missing, reads the certificate files they name, and never reads or writes the three config files after. The settings and those certificates live in `porter.db` (`Data/Migrations/Porter/0004_CreateSettings.sql`, one row per section and a table per list), so adding or changing a setting is "Change what Porter stores": its column, its row record in `Settings/SettingsCommands.cs`, and its owner's capture and load (`Dns/DnsServer.Settings.cs`, `DnsWebService.Settings.cs`, or `LogManager`'s `CaptureSettings` and `LoadSettings`). `SettingsImportTests` checks the fixtures import with nothing lost: `SettingsRig.Describe` of the settings loaded from `porter.db` must equal that of the fixtures read straight from the files, and the loaded settings must write the fixtures' bytes back. The upstream readers (`ReadConfigFrom` in `DnsServer`, `DnsWebService`, and `LogManager`) stay for that import and for backup restore, and the writers only fill backup zips.
4. Zone files are import-only too. The first start whose `porter.db` has no `zone_import` row reads every `*.zone` file in `zones/` and in the config folder itself, where older releases kept them, and writes every zone and that row in one transaction; a file it can't read fails the start and imports nothing. They are never read or written after, even once every zone is deleted. Zones, their options, records, history, and DNSSEC keys live in `porter.db` (`Data/Migrations/Porter/0005_CreateZones.sql`), so changing what a zone keeps is "Change what Porter stores": its column, `ZoneStorage/ZoneCommands.cs`, and `StoredZone`'s `Capture` and `ToZone`. `ZoneAndScopeConfigCompatibilityTests` checks each fixture imports with nothing lost: `ZoneStore.Describe` of the zone loaded from `porter.db` must equal that of the fixture read straight from the file, and the loaded zone must write the fixture's bytes back. The zone file reader (`AuthZoneManager.LoadZoneFrom`) and writer (`WriteZoneTo`) stay for that import, backups, and the snapshots that put a zone back after a failed change.
5. DHCP scope files are import-only too. The first start whose `porter.db` has no `dhcp_import` row reads every `*.scope` file in `scopes/`, or makes upstream's default scope when there is no `scopes/` folder, and writes every scope and that row in one transaction; a file it can't read, or one scope in two files, fails the start and imports nothing. They are never read or written after. Scopes, their options, exclusions, reservations, leases, and declined addresses live in `porter.db` (`Data/Migrations/Porter/0006_CreateDhcp.sql`), so changing what a scope keeps is "Change what Porter stores": its column, `Dhcp/DhcpCommands.cs`, and `Scope.Storage.cs`'s `Capture` and stored-scope constructor. `ZoneAndScopeConfigCompatibilityTests` checks the fixture imports with nothing lost: `ScopeStore.Describe` of the scope loaded from `porter.db` must equal that of the fixture read straight from the file, and the loaded scope must write the fixture's bytes back. The scope file reader (`Scope`'s `Stream` constructor) and writer (`Scope.WriteTo`) stay for that import and for backups. An endpoint that changes a scope awaits `DhcpServer.SaveScopeAsync` (the add, rename, delete, enable, and disable calls save on their own); lease changes made by DHCP itself are written by the server's 10-second upkeep and at stop.
6. Statistics files are import-only too. The first start whose `history.db` has no `stats_import` row reads every `*.stat` and `*.dstat` file in `stats/` and writes their minutes and day summaries and that row in one transaction. Unlike the other imports, a file it can't read is logged and skipped, since upstream rewrote the current hour's file every minute and a power cut can leave one cut short. They are never read or written after. Each minute's counts and each finished day's summary live in `history.db` (`Data/Migrations/History/0001_CreateStatistics.sql`), so changing what statistics keep is "Change what Porter stores": its column, `Statistics/StatsCommands.cs`, and the row constructor and `WriteToAsync` of `StatCounter` in `Dns/StatsManager.Storage.cs`. `StatsStorageTests` checks stat files import with nothing lost, and `StatsQueryTests` checks the charts over them. Those tests write the files themselves (`UpstreamStatFiles`), because the upstream fixtures hold none. The stat file readers (the `BinaryReader` constructors of `HourlyStats` and `StatCounter`) stay for that import and for backup restore, and the writers only fill backup zips.

**Change the new console.**

1. Edit `DnsServerCore/console/`: plain ES modules and hand-written CSS under `assets/`, with no build step and no packages. The csproj copies the folder by glob, so a new file needs no project change.
2. Build and test as above. `ConsoleFilesTests` checks that every file the page loads and every relative import exists, and that no file uses inline script, a `style` attribute, or an `on…` attribute, which the console's Content-Security-Policy blocks.
3. Check it in a browser: write a config folder whose DNS endpoint is on loopback (as `tools/perf/DnsPerf` does; use a throwaway folder, since the first start moves any upstream files in it to `imported/`), run `DnsServerApp` from the Release build with `DNS_SERVER_WEB_SERVICE_LOCAL_ADDRESSES=127.0.0.1`, a free `DNS_SERVER_WEB_SERVICE_HTTP_PORT`, and `DNS_SERVER_ADMIN_PASSWORD`, then open `http://localhost:<port>/console/`. Use `localhost`, not `127.0.0.1`: the session cookie is `Secure`, and browsers accept that over plain HTTP only for `localhost`. There is no JS test runner, since the machine has no Node, so keep logic that needs testing small and check it there.

**Change what Porter stores.** Porter's data lives in `porter.db` in the config folder, and the statistics (and later the query log) in `history.db` beside it, both reached through `jmw.database.sqlite`. `DnsServerCore/Data/DataStore.cs` opens each database with `SqliteDataSource`, without pooling, and applies its migrations first thing in `DnsWebService.StartAsync`; a failed migration fails the start and the log names the database, the script, and the SQLite error.

1. A table: add `DnsServerCore/Data/Migrations/Porter/NNNN_Verb.sql`, the next number, or the same under `Migrations/History/` for `history.db`. Never edit a script that has shipped; add one. Tables are `STRICT`, times are `INTEGER` Unix milliseconds (`DateTimeOffset`, converted with `StoredTime.From`), IP and MAC addresses are `BLOB`, and every foreign key column gets an index (a primary key that starts with it counts).
2. A command: a `.sql` file in the feature's `Sql/` folder (one statement, `$camelCase` parameters, every expression column `CAST` to its storage class), and a `static partial` method with `[DatabaseCommand("Sql/Name.sql")]` in the feature's `*Commands` class, which carries `[CommandDatabase(DatabaseName.Porter)]` or `[CommandDatabase(DatabaseName.History)]`. A command returning no rows returns `IAsyncEnumerable<NoRows>` and runs with `.ExecuteAsync(cancellationToken)`. A paged list adds `[SortableBy]`, and the validator then needs an index on each sort key. The csproj picks up every `**\Sql\*.sql`, so a new file needs no project change.
3. Writes that belong together share one `connection.BeginTransaction()` (it issues `BEGIN IMMEDIATE`). Read a result to a list before running another command on the connection.
4. Build and test. `CommandValidatorTests` runs every command's generated validator against `:memory:` migrated with its class's database, and fails a command class with no `[CommandDatabase]` or a command with no validator. The validators are compiled only into a Debug build (or one that defines `EMIT_DB_VALIDATORS`, which nothing here does), so run the tests without `-c Release`. A validator runs its command with every number zero, so a `CHECK` that zero fails on a column the command inserts makes an `INSERT ... RETURNING` fail validation with "Property count mismatch". A foreign key column does the same, since the placeholder value points at no row: insert without `RETURNING` and read the id with a second command, as `Blocking/Sql/SelectLastBlockingRuleId.sql` does. An expression column validates as nullable, so its property is nullable too.

**Port an upstream security fix.** Only security fixes are ported; everything else upstream does is ignored. The full procedure is in [UPSTREAM.md](UPSTREAM.md).

1. `git fetch upstream --tags` and `git fetch library-upstream`.
2. Server fixes are ported by hand into wherever that code lives now. Library fixes apply one commit at a time: `git show <commit> | git apply -3 --directory=TechnitiumLibrary`.
3. Move the "Checked through" table in `UPSTREAM.md` forward, and `UpstreamCheckedThrough` in `DnsServerCore/DnsServerCore.csproj` with it, in the same commit as the last fix, or alone if no fix applied.

**Remove a feature.**

1. Delete the code, its API endpoints, its console JS, and its references. Use `dotnet sln DnsServer.sln remove <abs-path>` for a whole project, with absolute paths, since relative ones resolve against the shell's working directory.
2. Build, test, and publish as above.
3. Add the feature to the skip list in `UPSTREAM.md`, so later security triage can skip upstream fixes to it. A feature that moves into the core code isn't skip-listed (see UPSTREAM.md).

## Decision table

| Change | Where it goes |
|---|---|
| A fix or feature in DNS handling, zones, blocking, the API, or the console | Server projects (`DnsServerCore*`, `DnsServerApp`) |
| A bug in DNS message parsing, the resolver client, or a transport | Port upstream's library fix if there is one. Otherwise fix it in `TechnitiumLibrary/` and list it under "Local changes to TechnitiumLibrary" in `UPSTREAM.md`, because `git apply -3` will conflict with it on a later library fix |
| A new console page | Its `render` on the page's entry in `DnsServerCore/console/assets/pages.js`, calling the server only through `assets/api.js`. Page state (tabs, filters, selection) lives in the URL; see `assets/router.js` |
| A new project reference to the library | `ProjectReference` through `$(RepoRoot)`, as below |
| New or rewritten code | Follow Boss's global C# rules. Upstream code you aren't otherwise changing keeps its style |

## Example: referencing a library project

From `Apps/AutoPtrApp/AutoPtrApp.csproj`. `Private=false` keeps apps from bundling a second copy of the library the server already loads:

```xml
<ProjectReference Include="$(RepoRoot)TechnitiumLibrary\TechnitiumLibrary.Net\TechnitiumLibrary.Net.csproj">
	<Private>false</Private>
</ProjectReference>
```

## Gotchas

- Don't hold back a restructure or a rewrite to keep a file close to upstream. Do keep each change to its own purpose: restyling code the change doesn't otherwise touch buries the real diff. Only upstream security fixes get ported: by hand for the server, as per-commit diffs for the library.
- Don't add a `Reference` with a `HintPath` to a library DLL. Do use a `ProjectReference`. The prebuilt-DLL layout upstream uses (a sibling `TechnitiumLibrary` checkout) does not exist here.
- Don't add `named.root` or `root-anchors.xml` to DnsServerCore. Do leave them in `TechnitiumLibrary.Net`, whose `DnsClient` reads them from beside its own assembly.
- Don't create certificates with private keys in tests (`CreateSelfSigned`, `CopyWithPrivateKey`, `LoadPkcs12`). On macOS each one makes a temporary keychain, and a suite making hundreds deadlocked securityd and hung every keychain client until a reboot. Sign test certificates with an `X509SignatureGenerator` and no attached key. Keep `webServiceUseSelfSignedTlsCertificate` false in fixtures, since loading it creates one.
- Don't put a feed token in `nuget.config` or on a command line. Do export `NuGetPackageSourceCredentials_walljmdotcom` in the same shell call as the build, as [build.md](build.md) shows; a restore of the `JMW.*` packages fails without it.
- Don't trust an incremental build after moving or renaming migration scripts. Do delete `DnsServerCore/obj/*/Microsoft.Extensions.FileProviders.Embedded.Manifest.xml` first: the manifest isn't rebuilt when only the embedded items' paths change, and a stale one fails every migration with "Invalid path".
- Don't write a state file in the config folder for new data. Do add a table to `porter.db`, or to `history.db` for history that can grow or be wiped on its own, since upstream's file formats are import-only (PLAN.md).
- Don't save a settings change on a timer from a request. Do await `IApiHost.SaveSettingsAsync` (or `DnsWebService.SaveSettingsAsync` in the old API) before the response, as the settings PUTs do, so the change is on disk when the caller hears it's done. `SaveSettingsSoon` is for changes no request waits on, such as a renewed certificate file. Zones work the same way: an endpoint that changes a zone awaits `AuthZoneManager.SaveZoneAsync` for each zone it touched, and `SaveZoneSoon` is for the engine's own changes (transfers, refreshes, DNSSEC maintenance, record expiry, dynamic updates, DHCP). The old API's `/api/zones/*` calls are covered by its middleware, which writes every pending zone before it answers.
- Don't compare a stored time with one still in memory to the tick. Do expect milliseconds: `porter.db` keeps them, so a test clock starts on a whole millisecond (`ManualTime.WholeMillisecondNow()`).
- Don't trust the embedded file manifest after changing only an `EmbeddedResource`'s metadata. Do delete `DnsServerCore/obj/<config>/Microsoft.Extensions.FileProviders.Embedded.Manifest.xml` and `DnsServerCore.EmbeddedFilesManifest.cache` beside it: the manifest is regenerated only when the list of items changes.
- Don't touch the production deployment. Do test a PorterDNS build on other ports with a scratch config folder. Production is managed outside this repo, and changes to it need Boss's approval.

## References

- [PLAN.md](PLAN.md): what the fork keeps, Boss's settled decisions, and the work still planned. Read it before starting a removal or a new feature.
- [build.md](build.md): building and publishing, and what the Docker image copies.
- [UPSTREAM.md](UPSTREAM.md): how far each upstream has been checked, how to find and port a security fix, the skip list, and local library changes.
- [APIDOCS.md](APIDOCS.md): the HTTP API the web console calls. Read it before changing an endpoint or the console.
- [SupportedRFCs.md](SupportedRFCs.md): which DNS RFCs the server implements.
- [CHANGELOG.md](CHANGELOG.md): upstream's release notes up to the fork. Later entries are in upstream's copy (`git show upstream/master:CHANGELOG.md`).
- [DockerEnvironmentVariables.md](DockerEnvironmentVariables.md): the `DNS_SERVER_*` settings the container reads on first start.
