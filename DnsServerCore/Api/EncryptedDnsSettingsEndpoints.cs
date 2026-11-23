#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using DnsServerCore.Dns;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using TechnitiumLibrary.Net;

namespace DnsServerCore.Api;

internal sealed record CertificateResponse(string Subject, string Issuer, DateTime ExpiresAt);

/// <param name="CertificatePath">A .pfx or .p12 file, relative to the config folder or absolute; null for none.</param>
/// <param name="Certificate">The certificate loaded from that file, or null when none is.</param>
/// <param name="PlainHttpDoh">DNS over HTTP without TLS, for a reverse proxy that handles TLS.</param>
/// <param name="TrustedProxies">Proxies whose PROXY protocol header and real-IP header are believed.</param>
internal sealed record EncryptedDnsSettingsResponse(
    bool Dot,
    int DotPort,
    bool Doh,
    int DohPort,
    bool Doq,
    int DoqPort,
    string? CertificatePath,
    bool CertificatePasswordSet,
    CertificateResponse? Certificate,
    bool PlainHttpDoh,
    int PlainHttpDohPort,
    bool ProxyProtocolUdp,
    int ProxyProtocolUdpPort,
    bool ProxyProtocolTcp,
    int ProxyProtocolTcpPort,
    IReadOnlyList<string> TrustedProxies,
    string RealIpHeader
);

/// <param name="CertificatePath">Null or empty removes the certificate.</param>
/// <param name="CertificatePassword">Absent or null keeps the stored password; a string replaces it.</param>
internal sealed record EncryptedDnsSettingsRequest(
    bool? Dot,
    int? DotPort,
    bool? Doh,
    int? DohPort,
    bool? Doq,
    int? DoqPort,
    string? CertificatePath,
    string? CertificatePassword,
    bool? PlainHttpDoh,
    int? PlainHttpDohPort,
    bool? ProxyProtocolUdp,
    int? ProxyProtocolUdpPort,
    bool? ProxyProtocolTcp,
    int? ProxyProtocolTcpPort,
    IReadOnlyList<string?>? TrustedProxies,
    string? RealIpHeader
);

/// <summary>
/// /api/v1/settings/encrypted-dns: DNS over TLS, HTTPS, and QUIC, the certificate they share, and the options for a
/// reverse proxy in front of the server. A change to a protocol, a port, or whether a certificate is loaded restarts
/// the DNS listeners after the response. The certificate password is write-only.
/// </summary>
internal sealed class EncryptedDnsSettingsEndpoints
{
    private const int MaxLength = 255;

    private readonly SettingsStore _store;

    private EncryptedDnsSettingsEndpoints(SettingsStore store)
    {
        _store = store;
    }

    public static void Map(RouteGroupBuilder settings, SettingsStore store)
    {
        EncryptedDnsSettingsEndpoints endpoints = new(store);
        settings.MapGet("/encrypted-dns", endpoints.Get);
        settings.MapPut("/encrypted-dns", endpoints.ReplaceAsync);
    }

    private IResult Get() => ApiJson.Ok(Describe(_store.Server));

    private async Task<IResult> ReplaceAsync(HttpContext context, CancellationToken cancellationToken)
    {
        EncryptedDnsSettingsRequest body = await ApiJson.ReadBodyAsync<EncryptedDnsSettingsRequest>(
            context.Request,
            cancellationToken
        );

        await _store.Gate.WaitAsync(cancellationToken);
        try
        {
            FieldErrors errors = new();
            bool dot = errors.Flag(body.Dot, "dot");
            bool doh = errors.Flag(body.Doh, "doh");
            bool doq = errors.Flag(body.Doq, "doq");
            bool plainHttpDoh = errors.Flag(body.PlainHttpDoh, "plainHttpDoh");
            bool proxyUdp = errors.Flag(body.ProxyProtocolUdp, "proxyProtocolUdp");
            bool proxyTcp = errors.Flag(body.ProxyProtocolTcp, "proxyProtocolTcp");

            int dotPort = Port(body.DotPort, "dotPort", errors, allow853: true);
            int dohPort = Port(body.DohPort, "dohPort", errors, allow853: false);
            int doqPort = Port(body.DoqPort, "doqPort", errors, allow853: true);
            int plainHttpDohPort = Port(body.PlainHttpDohPort, "plainHttpDohPort", errors, allow853: false);
            int proxyUdpPort = errors.Number(body.ProxyProtocolUdpPort, "proxyProtocolUdpPort", 1, ushort.MaxValue);
            int proxyTcpPort = errors.Number(body.ProxyProtocolTcpPort, "proxyProtocolTcpPort", 1, ushort.MaxValue);

            List<NetworkAccessControl> trustedProxies = errors.AccessList(body.TrustedProxies, "trustedProxies");
            string realIpHeader = errors.HeaderName(body.RealIpHeader, "realIpHeader");

            if (doq && !SettingsStore.QuicSupported())
                errors.Add("doq", SettingsStore.NoQuicMessage);

            string? path = string.IsNullOrWhiteSpace(body.CertificatePath) ? null : body.CertificatePath.Trim();
            if ((path is not null) && ((path.Length > MaxLength) || !CertificateFiles.HasExtension(path)))
                errors.Add("certificatePath", CertificateFiles.PathMessage);

            if (body.CertificatePassword?.Length > MaxLength)
                errors.Add("certificatePassword", "Use at most 255 characters.");

            if (errors.Any)
                return errors.ToProblem();

            DnsServer server = _store.Server;
            bool hadCertificate = server.DnsTlsCertificate is not null;

            if (path is null)
            {
                server.RemoveDnsTlsCertificate();
            }
            else
            {
                string? password = body.CertificatePassword ?? server.DnsTlsCertificatePassword;
                bool samePath = string.Equals(path, server.DnsTlsCertificatePath, StringComparison.Ordinal);
                // A relative path is under the config folder, as the engine reads it.
                if ((!samePath || (password != server.DnsTlsCertificatePassword))
                    && (CertificateFiles.Load(
                        _store.Host.Log.ConvertToAbsolutePath(path),
                        () => server.SetDnsTlsCertificate(path, password, true)
                    ) is string problem))
                {
                    errors.Add("certificatePath", problem);
                    return errors.ToProblem();
                }
            }

            bool restart = (dot != server.EnableDnsOverTls) || (doh != server.EnableDnsOverHttps)
                || (doq != server.EnableDnsOverQuic) || (plainHttpDoh != server.EnableDnsOverHttp)
                || (proxyUdp != server.EnableDnsOverUdpProxy) || (proxyTcp != server.EnableDnsOverTcpProxy)
                || (dotPort != server.DnsOverTlsPort) || (dohPort != server.DnsOverHttpsPort)
                || (doqPort != server.DnsOverQuicPort) || (plainHttpDohPort != server.DnsOverHttpPort)
                || (proxyUdpPort != server.DnsOverUdpProxyPort) || (proxyTcpPort != server.DnsOverTcpProxyPort)
                || ((hadCertificate != (server.DnsTlsCertificate is not null)) && (dot || doh || doq));

            server.EnableDnsOverTls = dot;
            server.EnableDnsOverHttps = doh;
            server.EnableDnsOverQuic = doq;
            server.EnableDnsOverHttp = plainHttpDoh;
            server.EnableDnsOverUdpProxy = proxyUdp;
            server.EnableDnsOverTcpProxy = proxyTcp;
            server.DnsOverTlsPort = dotPort;
            server.DnsOverHttpsPort = dohPort;
            server.DnsOverQuicPort = doqPort;
            server.DnsOverHttpPort = plainHttpDohPort;
            server.DnsOverUdpProxyPort = proxyUdpPort;
            server.DnsOverTcpProxyPort = proxyTcpPort;
            server.DnsReverseProxyNetworkACL = trustedProxies;
            server.DnsOverHttpRealIpHeader = realIpHeader;

            await _store.SavedAsync(context, "Encrypted DNS");

            if (restart)
                _store.Host.RestartDnsService();

            return ApiJson.Ok(Describe(server));
        }
        finally
        {
            _store.Gate.Release();
        }
    }

    private static EncryptedDnsSettingsResponse Describe(DnsServer server)
    {
        X509Certificate2? certificate = server.DnsTlsCertificate;
        return new EncryptedDnsSettingsResponse(
            server.EnableDnsOverTls,
            server.DnsOverTlsPort,
            server.EnableDnsOverHttps,
            server.DnsOverHttpsPort,
            server.EnableDnsOverQuic,
            server.DnsOverQuicPort,
            server.DnsTlsCertificatePath,
            !string.IsNullOrEmpty(server.DnsTlsCertificatePassword),
            certificate is null
                ? null
                : new CertificateResponse(certificate.Subject, certificate.Issuer, certificate.NotAfter),
            server.EnableDnsOverHttp,
            server.DnsOverHttpPort,
            server.EnableDnsOverUdpProxy,
            server.DnsOverUdpProxyPort,
            server.EnableDnsOverTcpProxy,
            server.DnsOverTcpProxyPort,
            [.. (server.DnsReverseProxyNetworkACL ?? []).Select(static entry => entry.ToString())],
            server.DnsOverHttpRealIpHeader
        );
    }

    /// <summary>A port from 1 to 65535 other than 53, and other than 853 for anything served over HTTP.</summary>
    private static int Port(int? value, string field, FieldErrors errors, bool allow853)
    {
        int port = errors.Number(value, field, 1, ushort.MaxValue);
        if (errors.Has(field))
            return port;

        if (port == 53)
            errors.Add(field, "Port 53 is for plain DNS. Pick another port.");
        else if (!allow853 && (port == 853))
            errors.Add(field, "Port 853 is for DNS over TLS. Pick another port.");

        return port;
    }

}
