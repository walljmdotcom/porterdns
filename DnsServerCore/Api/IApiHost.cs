#nullable enable

using System.Net;
using DnsServerCore.Auth;
using Microsoft.AspNetCore.Http;

namespace DnsServerCore.Api;

/// <summary>What the /api/v1 endpoints need from the web service that hosts them.</summary>
internal interface IApiHost
{
    AuthManager AuthManager { get; }

    LogManager Log { get; }

    /// <summary>Whether the OIDC handler was registered when the web service started.</summary>
    bool SsoEnabled { get; }

    /// <summary>The client's address, taken from the real-IP header when a trusted proxy sent the request.</summary>
    IPEndPoint GetClientEndPoint(HttpContext context);

    /// <summary>Whether forwarded headers from this peer are believed. A null address is a Unix socket.</summary>
    bool IsTrustedProxy(IPAddress? address);
}
