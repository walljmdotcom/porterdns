# PorterDNS

PorterDNS is Boss's personal hard fork of Technitium DNS Server, for use on his home network and never shipped to anyone. `TechnitiumLibrary/` is a vendored, unmodified copy of upstream's DNS protocol library. Everything else is the server, its web console (`DnsServerCore/www/`), and the DNS apps under `Apps/`. "PorterDNS" is the repo name and branding only: namespaces, project names, and assembly names stay upstream's.

## Common workflows

**Build and check a change.** There are no tests yet, so a clean build plus a clean publish is the floor.

1. `dotnet build DnsServer.sln -c Release -nologo -v:minimal 2>&1 | grep -oE '(warning|error) [A-Z]+[0-9]+' | sort | uniq -c`
2. Expect no output. The solution builds with zero warnings, so any code that appears is new and yours.
3. `dotnet publish DnsServerApp/DnsServerApp.csproj -c Release` when the change touches project files, content files, or references. Duplicate output files only fail at publish (NETSDK1152), never at build.

**Port an upstream fix.** The full procedure is in [UPSTREAM.md](UPSTREAM.md).

1. `git fetch upstream --tags` and `git fetch library-upstream`.
2. Server fixes are ported by hand into the matching file. Library fixes apply as a diff: `git diff <synced-sha> <new-sha> | git apply -3 --directory=TechnitiumLibrary`.
3. Update the "Synced to" table in `UPSTREAM.md` in the same commit.

**Remove a feature.**

1. Delete the code, its API endpoints, its console JS, and its references. Use `dotnet sln DnsServer.sln remove <abs-path>` for a whole project, with absolute paths, since relative ones resolve against the shell's working directory.
2. Build and publish as above.
3. Add the feature to the skip list in `UPSTREAM.md`, so later ports know to ignore upstream changes to it.

## Decision table

| Change | Where it goes |
|---|---|
| A fix or feature in DNS handling, zones, blocking, the API, or the console | Server projects (`DnsServerCore*`, `DnsServerApp`) |
| A bug in DNS message parsing, the resolver client, or a transport | Port upstream's library fix if there is one. Otherwise fix it in `TechnitiumLibrary/` and note the local change in `UPSTREAM.md`, because `git apply` will hit it on the next library sync |
| A new project reference to the library | `ProjectReference` through `$(RepoRoot)`, as below |
| A brand-new file | Follow Boss's global C# rules. Existing upstream files keep upstream's style |

## Example: referencing a library project

From `Apps/AutoPtrApp/AutoPtrApp.csproj`. `Private=false` keeps apps from bundling a second copy of the library the server already loads:

```xml
<ProjectReference Include="$(RepoRoot)TechnitiumLibrary\TechnitiumLibrary.Net\TechnitiumLibrary.Net.csproj">
	<Private>false</Private>
</ProjectReference>
```

## Gotchas

- Don't reformat, restyle, or rename anything in an upstream file. Do keep each diff to the lines the change needs. Every unrelated line becomes a conflict the next time an upstream fix to that file gets ported.
- Don't add a `Reference` with a `HintPath` to a library DLL. Do use a `ProjectReference`. The prebuilt-DLL layout upstream uses (a sibling `TechnitiumLibrary` checkout) does not exist here.
- Don't add `named.root` or `root-anchors.xml` to DnsServerCore. Do leave them in `TechnitiumLibrary.Net`, whose `DnsClient` reads them from beside its own assembly.
- Don't build or reference the apps that are under `Apps/` but not in the solution. Their project files still point at the old DLL layout and won't build.
- Don't touch the production deployment. Do test a PorterDNS build on other ports with a scratch config folder. Production is managed outside this repo, and changes to it need Boss's approval.

## References

- [PLAN.md](PLAN.md): what the fork keeps, removes, and adds, in order. Read it before starting a removal or a new feature.
- [build.md](build.md): building and publishing, and what the Docker image copies.
- [UPSTREAM.md](UPSTREAM.md): sync points for both upstreams, how to port a release, and the list of removed features.
- [APIDOCS.md](APIDOCS.md): the HTTP API the web console calls. Read it before changing an endpoint or the console.
- [SupportedRFCs.md](SupportedRFCs.md): which DNS RFCs the server implements.
- [CHANGELOG.md](CHANGELOG.md): upstream's release notes, the starting point for porting.
- [DockerEnvironmentVariables.md](DockerEnvironmentVariables.md): the `DNS_SERVER_*` settings the container reads on first start.
