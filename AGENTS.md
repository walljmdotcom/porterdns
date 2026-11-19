# PorterDNS

PorterDNS is Boss's personal hard fork of Technitium DNS Server, for use on his home network and never shipped to anyone. `TechnitiumLibrary/` is a vendored copy of upstream's DNS protocol library, kept close to upstream so security fixes apply as a diff. Everything else is the server, its web console (`DnsServerCore/www/`), the DNS apps under `Apps/`, and the tests in `DnsServerCore.Tests/`. "PorterDNS" is the repo name and branding only: namespaces, project names, and assembly names stay upstream's.

## Common workflows

**Build and check a change.**

1. `dotnet build DnsServer.sln -c Release -nologo -v:minimal 2>&1 | grep -oE '(warning|error) [A-Z]+[0-9]+' | sort | uniq -c`
2. Expect no output. The solution builds with zero warnings, so any code that appears is new and yours.
3. `dotnet test --solution DnsServer.sln`, run from the repo root. `global.json` there switches `dotnet test` to Microsoft.Testing.Platform, and the .NET 10 SDK refuses the xUnit v3 project without it.
4. `dotnet publish DnsServerApp/DnsServerApp.csproj -c Release` when the change touches project files, content files, or references. Duplicate output files only fail at publish (NETSDK1152), never at build.

**Change a config file format.** The tests in `DnsServerCore.Tests/Config/` load config files that upstream Technitium 15.6.2 wrote and check that saving them writes the same content back. A failure there means the change breaks reading production's config. To rebuild the fixtures, run `tools/fixtures/generate-upstream.sh`, which needs Docker and network access.

**Port an upstream security fix.** Only security fixes are ported; everything else upstream does is ignored. The full procedure is in [UPSTREAM.md](UPSTREAM.md).

1. `git fetch upstream --tags` and `git fetch library-upstream`.
2. Server fixes are ported by hand into wherever that code lives now. Library fixes apply one commit at a time: `git show <commit> | git apply -3 --directory=TechnitiumLibrary`.
3. Move the "Checked through" table in `UPSTREAM.md` forward, in the same commit as the last fix, or alone if no fix applied.

**Remove a feature.**

1. Delete the code, its API endpoints, its console JS, and its references. Use `dotnet sln DnsServer.sln remove <abs-path>` for a whole project, with absolute paths, since relative ones resolve against the shell's working directory.
2. Build, test, and publish as above.
3. Add the feature to the skip list in `UPSTREAM.md`, so later security triage can skip upstream fixes to it. A feature that moves into the core code isn't skip-listed (see UPSTREAM.md).

## Decision table

| Change | Where it goes |
|---|---|
| A fix or feature in DNS handling, zones, blocking, the API, or the console | Server projects (`DnsServerCore*`, `DnsServerApp`) |
| A bug in DNS message parsing, the resolver client, or a transport | Port upstream's library fix if there is one. Otherwise fix it in `TechnitiumLibrary/` and list it under "Local changes to TechnitiumLibrary" in `UPSTREAM.md`, because `git apply -3` will conflict with it on a later library fix |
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
- Don't build or reference the apps that are under `Apps/` but not in the solution. Their project files still point at the old DLL layout and won't build.
- Don't create certificates with private keys in tests (`CreateSelfSigned`, `CopyWithPrivateKey`, `LoadPkcs12`). On macOS each one makes a temporary keychain, and a suite making hundreds deadlocked securityd and hung every keychain client until a reboot. Sign test certificates with an `X509SignatureGenerator` and no attached key. Keep `webServiceUseSelfSignedTlsCertificate` false in fixtures, since loading it creates one.
- Don't touch the production deployment. Do test a PorterDNS build on other ports with a scratch config folder. Production is managed outside this repo, and changes to it need Boss's approval.

## References

- [PLAN.md](PLAN.md): what the fork keeps, the work still planned, and open questions. Read it before starting a removal or a new feature.
- [build.md](build.md): building and publishing, and what the Docker image copies.
- [UPSTREAM.md](UPSTREAM.md): how far each upstream has been checked, how to find and port a security fix, the skip list, and local library changes.
- [APIDOCS.md](APIDOCS.md): the HTTP API the web console calls. Read it before changing an endpoint or the console.
- [SupportedRFCs.md](SupportedRFCs.md): which DNS RFCs the server implements.
- [CHANGELOG.md](CHANGELOG.md): upstream's release notes up to the fork. Later entries are in upstream's copy (`git show upstream/master:CHANGELOG.md`).
- [DockerEnvironmentVariables.md](DockerEnvironmentVariables.md): the `DNS_SERVER_*` settings the container reads on first start.
