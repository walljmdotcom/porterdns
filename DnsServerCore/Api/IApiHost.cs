#nullable enable

using System;
using System.Net;
using DnsServerCore.Auth;
using DnsServerCore.Dns;
using DnsServerCore.Dns.Applications;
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
}
