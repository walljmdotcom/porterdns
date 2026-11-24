#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using DnsServerCore.Auth;
using DnsServerCore.Blocking;
using DnsServerCore.Devices;
using DnsServerCore.Dhcp;
using DnsServerCore.Dns;
using DnsServerCore.Dns.Applications;
using DnsServerCore.History;
using Microsoft.AspNetCore.Http;

namespace DnsServerCore.Api;

/// <summary>What the /api/v1 endpoints need from the web service that hosts them.</summary>
internal interface IApiHost
{
    AuthManager AuthManager { get; }

    LogManager Log { get; }

    /// <summary>The live stream's subscribers, and the notices sent to them.</summary>
    ApiEvents Events { get; }

    /// <summary>The DNS server's statistics.</summary>
    StatsManager Stats { get; }

    /// <summary>The installed DNS apps.</summary>
    DnsApplicationManager Apps { get; }

    /// <summary>The DNS server the web service runs, for lookups and its cache.</summary>
    DnsServer DnsServer { get; }

    /// <summary>The DHCP server and its scopes.</summary>
    DhcpServer Dhcp { get; }

    /// <summary>The core blocking: lists, groups, rules, and pauses.</summary>
    BlockingManager Blocking { get; }

    /// <summary>The query log and the 15-minute statistics.</summary>
    QueryHistory History { get; }

    /// <summary>The rules that send listed names to forwarders of their own.</summary>
    Forwarding.ForwardingRules ForwardingRules { get; }

    /// <summary>Whether each listed forwarder answers.</summary>
    ForwarderHealth ForwarderHealth { get; }

    /// <summary>Protection from answers that point public names into private networks.</summary>
    Rebinding.RebindingProtection Rebinding { get; }

    /// <summary>The devices seen on the network.</summary>
    DeviceRegistry Devices { get; }

    /// <summary>The IEEE registries device vendors come from.</summary>
    VendorRegistry VendorRegistry { get; }

    /// <summary>The absolute path of the folder the server keeps its config in.</summary>
    string ConfigFolder { get; }

    /// <summary>When the server started, in UTC.</summary>
    DateTime StartedAt { get; }

    /// <summary>The server's domain name, which names it in authenticator apps.</summary>
    string ServerDomain { get; }

    /// <summary>Whether the OIDC handler was registered when the web service started.</summary>
    bool SsoEnabled { get; }

    /// <summary>The client's address, taken from the real-IP header when a trusted proxy sent the request.</summary>
    IPEndPoint GetClientEndPoint(HttpContext context);

    /// <summary>
    /// Whether the web service listens on this port, now or at the address it left within the last few minutes.
    /// </summary>
    bool IsWebServicePort(int port);

    /// <summary>Whether forwarded headers from this peer are believed. A null address is a Unix socket.</summary>
    bool IsTrustedProxy(IPAddress? address);

    /// <summary>
    /// Restarts the web service shortly after the current response is sent, so new sign-in settings take effect.
    /// </summary>
    void RestartWebService();

    /// <summary>
    /// Stops and starts the DNS server's listeners on a worker thread, so new end points, ports, and protocols take
    /// effect. Returns before the restart finishes.
    /// </summary>
    void RestartDnsService();

    /// <summary>
    /// Brings the web service in line with changed DNS settings: a self-signed certificate is made again for a new
    /// server name, and single sign-on's HTTP client follows the IPv6 mode.
    /// </summary>
    void DnsSettingsChanged(bool serverNameChanged);

    /// <summary>Where the console listens and how it serves HTTPS, as the web service holds them now.</summary>
    ConsoleSettingsState ConsoleSettings { get; }

    /// <summary>
    /// The TCP end points the web service's listeners hold now, including the addresses it left while the window
    /// after a move lasts.
    /// </summary>
    IReadOnlyList<IPEndPoint> WebServiceEndPoints { get; }

    /// <summary>
    /// Applies console settings that were already checked, and restarts the web service after the response when a
    /// listener changes, keeping the old addresses answering for the window after a move. A new certificate file is
    /// read and loaded first, and a file that doesn't load changes nothing. The caller saves the settings.
    /// </summary>
    /// <param name="certificatePassword">Null keeps the stored password.</param>
    /// <returns>Why the certificate file didn't load, or null.</returns>
    string? ApplyConsoleSettings(ConsoleSettings settings, string? certificatePassword);

    /// <summary>
    /// Writes every setting, and the certificates Porter keeps, to porter.db before returning, so a change reported
    /// done survives a restart or a power cut.
    /// </summary>
    Task SaveSettingsAsync();

    /// <summary>
    /// Writes a backup zip of <paramref name="parts"/> to <paramref name="zip"/>, each database as one consistent
    /// copy.
    /// </summary>
    Task BackupAsync(Stream zip, BackupParts parts, CancellationToken cancellationToken);

    /// <summary>
    /// Checks each of <paramref name="parts"/> in the backup and stages it beside the live files. Nothing the
    /// server is using changes until the restart that swaps the staged files in.
    /// </summary>
    /// <exception cref="InvalidDataException">
    /// A database in the backup is damaged, isn't Porter's, or is from a newer Porter. Nothing was staged, and the
    /// message is fit to show the caller.
    /// </exception>
    Task StageRestoreAsync(Stream zip, BackupParts parts, CancellationToken cancellationToken);

    /// <summary>Restarts the whole service a moment from now, after the response in flight is delivered.</summary>
    void RestartSoon();
}
