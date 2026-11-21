# Building PorterDNS

PorterDNS is a personal fork of Technitium DNS Server. The TechnitiumLibrary projects it uses are vendored under `TechnitiumLibrary/`, so one solution builds everything. It needs the .NET 10 SDK, and `libmsquic` at runtime for DNS-over-QUIC and HTTP/3.

```
dotnet build DnsServer.sln -c Release
```

The `JMW.*` packages come from the private walljmdotcom GitHub Packages feed, which `nuget.config` maps them to; everything else comes from nuget.org. A restore needs a GitHub token with `read:packages` in the environment variable NuGet reads for that feed. With the GitHub CLI signed in with that scope (`gh auth refresh -h github.com -s read:packages`):

```
export NuGetPackageSourceCredentials_walljmdotcom="Username=walljm;Password=$(gh auth token -h github.com)"
```

The solution builds the five DNS apps PorterDNS uses: AdvancedBlockingApp, AdvancedForwardingApp, AutoPtrApp, DnsRebindingProtectionApp, and QueryLogsSqliteApp.

The tests in `DnsServerCore.Tests/` run from the repo root, where `global.json` switches `dotnet test` to Microsoft.Testing.Platform:

```
dotnet test --solution DnsServer.sln
```

The Dockerfile copies the publish output of the host project, so publish before building an image:

```
dotnet publish DnsServerApp/DnsServerApp.csproj -c Release
docker build -t porterdns:latest .
```

How the fork tracks upstream fixes is in [UPSTREAM.md](UPSTREAM.md).
