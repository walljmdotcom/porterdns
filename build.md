# Building PorterDNS

PorterDNS is a personal fork of Technitium DNS Server. The TechnitiumLibrary projects it uses are vendored under `TechnitiumLibrary/`, so one solution builds everything. It needs the .NET 10 SDK, and `libmsquic` at runtime for DNS-over-QUIC and HTTP/3.

```
dotnet build DnsServer.sln -c Release
```

The `JMW.*` packages come from the private walljmdotcom GitHub Packages feed, which `nuget.config` maps them to; everything else comes from nuget.org. A restore needs a GitHub token with `read:packages` in the environment variable NuGet reads for that feed. With the GitHub CLI signed in with that scope (`gh auth refresh -h github.com -s read:packages`):

```
export NuGetPackageSourceCredentials_walljmdotcom="Username=walljm;Password=$(gh auth token -h github.com)"
```

Package versions are set in one place, `Directory.Packages.props` at the repo root, so a `PackageReference` names no version.

A normal build doesn't run the .NET analyzers. The zero-warning check is the analysis build, which runs them, along with the code style rules `.editorconfig` turns on by name, and turns every warning into an error. Run it before committing:

```
dotnet build DnsServer.sln -c Release -p:Analyze=true
```

The tests in `DnsServerCore.Tests/` run from the repo root, where `global.json` switches `dotnet test` to Microsoft.Testing.Platform:

```
dotnet test --solution DnsServer.sln
```

The Dockerfile copies the publish output of the host project, so publish before building an image:

```
dotnet publish DnsServerApp/DnsServerApp.csproj -c Release
docker build -t porterdns:latest .
```

## CI

`.github/workflows/ci.yml` runs on GitHub-hosted Ubuntu for every push to `main` and every pull request: the analysis build, the tests, and the publish. A pushed tag `v<major>.<minor>.<patch>` also builds the image and pushes it to `ghcr.io/walljmdotcom/porterdns:<version>`, the tag production pins. The workflow reads the `JMW.*` feed with its own token, so each of those packages grants this repository read access under the package's "Manage Actions access" setting.

How the fork tracks upstream fixes is in [UPSTREAM.md](UPSTREAM.md).
