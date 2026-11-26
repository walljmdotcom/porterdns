#nullable enable

using System;
using System.Reflection;
using System.Runtime.InteropServices;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace DnsServerCore.Api;

/// <param name="Version">Porter's own version.</param>
/// <param name="Commit">The git commit the build came from, or null when it was built outside a checkout.</param>
/// <param name="UpstreamVersion">The Technitium release Porter forked from.</param>
/// <param name="SecurityCheckedThrough">The upstream release whose security fixes have all been reviewed.</param>
/// <param name="Container">Whether the server runs in a .NET container image.</param>
/// <param name="Today">The server's date (<see cref="ServerDay"/>), which every count of today follows.</param>
internal sealed record SystemResponse(
    string ServerName,
    string Version,
    string? Commit,
    string UpstreamVersion,
    string SecurityCheckedThrough,
    string Runtime,
    string Os,
    string Architecture,
    bool Container,
    DateTime StartedAt,
    string ConfigFolder,
    DateOnly Today
);

/// <summary>/api/v1/system: what is running, for the rail and About. Any caller may read it.</summary>
internal static class SystemEndpoints
{
    public static void Map(RouteGroupBuilder api, IApiHost host)
    {
        api.MapGet("/system", () => ApiJson.Ok(Describe(host))).AllowAnySignedInCaller();
    }

    private static SystemResponse Describe(IApiHost host) =>
        new(
            host.ServerDomain,
            BuildInfo.PorterVersion,
            BuildInfo.Commit,
            BuildInfo.UpstreamVersion,
            BuildInfo.SecurityCheckedThrough,
            RuntimeInformation.FrameworkDescription,
            OsName(),
            RuntimeInformation.OSArchitecture.ToString().ToLowerInvariant(),
            // Microsoft's .NET container images set this.
            string.Equals(
                Environment.GetEnvironmentVariable("DOTNET_RUNNING_IN_CONTAINER"),
                "true",
                StringComparison.OrdinalIgnoreCase
            ),
            host.StartedAt,
            host.ConfigFolder,
            ServerDay.Today(host.Clock)
        );

    private static string OsName()
    {
        if (OperatingSystem.IsLinux())
            return "Linux";

        if (OperatingSystem.IsWindows())
            return "Windows";

        if (OperatingSystem.IsMacOS())
            return "macOS";

        if (OperatingSystem.IsFreeBSD())
            return "FreeBSD";

        return RuntimeInformation.OSDescription;
    }
}

/// <summary>The versions the build wrote into DnsServerCore's assembly metadata.</summary>
internal static class BuildInfo
{
    public static string PorterVersion { get; } = Metadata("PorterVersion") ?? "unknown";

    public static string? Commit { get; } = Metadata("SourceRevisionId");

    public static string UpstreamVersion { get; } = Metadata("UpstreamVersion") ?? "unknown";

    public static string SecurityCheckedThrough { get; } = Metadata("UpstreamCheckedThrough") ?? "unknown";

    private static string? Metadata(string key)
    {
        foreach (AssemblyMetadataAttribute attribute in
            typeof(BuildInfo).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>())
        {
            if (string.Equals(attribute.Key, key, StringComparison.Ordinal) && !string.IsNullOrEmpty(attribute.Value))
                return attribute.Value;
        }

        return null;
    }
}
