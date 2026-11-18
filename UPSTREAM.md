# Upstream sync

PorterDNS is a hard fork of two GPL-3.0 repos. Nothing is merged from either; fixes are ported by hand, one upstream release at a time, so history stays linear.

| Upstream | Remote | Synced to |
|---|---|---|
| [DnsServer](https://github.com/TechnitiumSoftware/DnsServer) | `upstream` | v15.6.2, plus the changelog commit after it (`c11fec68`) |
| [TechnitiumLibrary](https://github.com/TechnitiumSoftware/TechnitiumLibrary) | `library-upstream` | `4a5a530a` (master, 2026-10-17), the build v15.6.2 shipped with |

Update the table whenever a sync lands.

The tag `fork-point` marks `c11fec68`, the last upstream DnsServer commit before PorterDNS diverged. It never moves: `git diff fork-point main` shows everything PorterDNS has changed, and `git log fork-point..upstream/master` lists every upstream commit since the fork.

## Porting a release

**DnsServer.** Read the release's entry in upstream's `CHANGELOG.md`, then the commits behind it:

```
git fetch upstream --tags
git log --oneline <synced-tag>..<new-tag>
git show <commit>
```

Upstream commits each touch one file and often mix a fix with unrelated changes, so cherry-picks rarely apply once a file has diverged. Port the fix itself by hand. Skip anything that only touches code PorterDNS removed: the Windows service, tray app, and installer, LDAP sign-in, clustering and catalog zones, the app store and app auto-update, the server update check, pre-v42 config migration, and the apps under `Apps/` that are not in the solution. Add each feature here as its removal lands.

**TechnitiumLibrary.** The vendored copy stays unmodified, so upstream's diff applies directly:

```
git fetch library-upstream
git diff <synced-sha> <new-sha> | git apply -3 --directory=TechnitiumLibrary
```

Pick the library commit a DnsServer release shipped with: upstream bumps the library's assembly version in a commit titled "assembly version updated for release" shortly before each server release.
