#nullable enable

using System;
using System.Net;
using System.Threading.Tasks;
using DnsServerCore.Api;
using DnsServerCore.Auth;
using DnsServerCore.Dhcp;
using DnsServerCore.Dns;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using TechnitiumLibrary.Net;
using TechnitiumLibrary.Net.Http.Client;

namespace DnsServerCore;

public sealed partial class DnsWebService : IApiHost
{
    /// <summary>
    /// Adds endpoints to the /api/v1 group when the web service starts, after the API's own. Tests use it to add
    /// endpoints that exercise the group's filters.
    /// </summary>
    internal Action<RouteGroupBuilder>? ConfigureApiV1 { get; set; }

    /// <summary>
    /// Where the DHCP server reads interfaces and binds port 67. Null, the default, uses the host's. Tests replace it
    /// before the service starts, so no test binds port 67.
    /// </summary>
    internal IDhcpNetwork? DhcpNetwork { get; set; }

    /// <summary>
    /// The clock whose time zone sets the server's day, for every count of today. Tests replace it before the
    /// service starts to pick the zone.
    /// </summary>
    internal TimeProvider Clock { get; set; } = TimeProvider.System;

    TimeProvider IApiHost.Clock => Clock;

    DhcpServer IApiHost.Dhcp => _dhcpServer;

    AuthManager IApiHost.AuthManager => _authManager;

    LogManager IApiHost.Log => _log;

    ApiEvents IApiHost.Events => _apiEvents;

    StatsManager IApiHost.Stats => _dnsServer.StatsManager;

    DnsServer IApiHost.DnsServer => _dnsServer;

    bool IApiHost.IsWebServicePort(int port) => IsWebServicePort(port);

    string IApiHost.ConfigFolder => _configFolder;

    DateTime IApiHost.StartedAt => _uptimestamp;

    string IApiHost.ServerDomain => _dnsServer.ServerDomain;

    bool IApiHost.SsoEnabled => _ssoEnabled;

    void IApiHost.RestartWebService() => RestartService(false, true);

    void IApiHost.RestartDnsService() => RestartService(true, false);

    Task IApiHost.SaveSettingsAsync() => SaveSettingsAsync();

    void IApiHost.DnsSettingsChanged(bool serverNameChanged)
    {
        if (serverNameChanged)
            CheckAndLoadSelfSignedCertificate(true, false);

        if (_ssoHttpHandler is HttpClientNetworkHandler handler)
            handler.NetworkType = HttpClientNetworkHandler.GetNetworkType(_dnsServer.IPv6Mode);
    }

    IPEndPoint IApiHost.GetClientEndPoint(HttpContext context) => GetRemoteEndPoint(context);

    /// <remarks>A Unix socket counts as trusted, as it does for the real-IP header.</remarks>
    bool IApiHost.IsTrustedProxy(IPAddress? address)
    {
        if (address is null)
            return true;

        if (address.IsIPv4MappedToIPv6)
            address = address.MapToIPv4();

        return NetworkAccessControl.IsAddressAllowed(address, _webServiceReverseProxyAddresses);
    }
}
