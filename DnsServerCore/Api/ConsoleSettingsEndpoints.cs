#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using TechnitiumLibrary.Net;

namespace DnsServerCore.Api;

/// <summary>Where the console listens and how it serves HTTPS, in the engine's terms.</summary>
/// <param name="SelfSigned">Serve HTTPS with a certificate Porter makes, in place of a file.</param>
/// <param name="CertificatePath">A .pfx or .p12 file, relative to the config folder or absolute; null for none.</param>
/// <param name="TrustedProxies">Proxies whose forwarded headers and real-IP header are believed.</param>
/// <param name="FrameAncestors">The CSP frame-ancestors source list the console's pages send.</param>
internal sealed record ConsoleSettings(
    IReadOnlyList<IPAddress> ListenAddresses,
    int HttpPort,
    bool Https,
    int HttpsPort,
    bool SelfSigned,
    string? CertificatePath,
    bool RedirectHttp,
    bool Http3,
    IReadOnlyList<NetworkAccessControl> TrustedProxies,
    string RealIpHeader,
    string FrameAncestors
);

/// <param name="Certificate">The certificate HTTPS serves now, or null when none is loaded.</param>
internal sealed record ConsoleSettingsState(
    ConsoleSettings Settings,
    bool CertificatePasswordSet,
    X509Certificate2? Certificate
);

/// <param name="Certificate"><c>file</c> or <c>selfSigned</c>.</param>
/// <param name="LoadedCertificate">The certificate HTTPS serves now, or null when none is loaded.</param>
internal sealed record ConsoleSettingsResponse(
    IReadOnlyList<string> ListenAddresses,
    int HttpPort,
    bool Https,
    int HttpsPort,
    string Certificate,
    string? CertificatePath,
    bool CertificatePasswordSet,
    CertificateResponse? LoadedCertificate,
    bool RedirectHttp,
    bool Http3,
    IReadOnlyList<string> TrustedProxies,
    string RealIpHeader,
    string FrameAncestors
);

/// <param name="CertificatePassword">Absent or null keeps the stored password; a string replaces it.</param>
internal sealed record ConsoleSettingsRequest(
    IReadOnlyList<string?>? ListenAddresses,
    int? HttpPort,
    bool? Https,
    int? HttpsPort,
    string? Certificate,
    string? CertificatePath,
    string? CertificatePassword,
    bool? RedirectHttp,
    bool? Http3,
    IReadOnlyList<string?>? TrustedProxies,
    string? RealIpHeader,
    string? FrameAncestors
);

/// <summary>
/// /api/v1/settings/console: where the console listens, its HTTPS certificate, HTTP/3, the reverse proxy in front of
/// it, and which pages may frame it. A change to a listener restarts the web service after the response, and the
/// console keeps answering at the addresses it left for two minutes. A new address that can't be bound is refused
/// with 409 <c>port-in-use</c>, changing nothing. The certificate password is write-only.
/// </summary>
internal sealed partial class ConsoleSettingsEndpoints
{
    private const string FileCertificate = "file";
    private const string SelfSignedCertificate = "selfSigned";

    private readonly SettingsStore _store;

    private ConsoleSettingsEndpoints(SettingsStore store)
    {
        _store = store;
    }

    public static void Map(RouteGroupBuilder settings, SettingsStore store)
    {
        ConsoleSettingsEndpoints endpoints = new(store);
        settings.MapGet("/console", endpoints.Get);
        settings.MapPut("/console", endpoints.ReplaceAsync);
    }

    private IResult Get() => ApiJson.Ok(Describe(_store.Host.ConsoleSettings));

    private async Task<IResult> ReplaceAsync(HttpContext context, CancellationToken cancellationToken)
    {
        ConsoleSettingsRequest body = await ApiJson.ReadBodyAsync<ConsoleSettingsRequest>(
            context.Request,
            cancellationToken
        );

        await _store.Gate.WaitAsync(cancellationToken);
        try
        {
            ConsoleSettings current = _store.Host.ConsoleSettings.Settings;
            FieldErrors errors = new();

            List<IPAddress> addresses = ReadAddresses(body.ListenAddresses, errors);
            int httpPort = errors.Number(body.HttpPort, "httpPort", 1, ushort.MaxValue);
            int httpsPort = errors.Number(body.HttpsPort, "httpsPort", 1, ushort.MaxValue);
            bool https = errors.Flag(body.Https, "https");
            bool redirectHttp = errors.Flag(body.RedirectHttp, "redirectHttp");
            bool http3 = errors.Flag(body.Http3, "http3");
            List<NetworkAccessControl> trustedProxies = errors.AccessList(body.TrustedProxies, "trustedProxies");
            string realIpHeader = errors.HeaderName(body.RealIpHeader, "realIpHeader");
            string frameAncestors = ReadFrameAncestors(body.FrameAncestors, errors);

            if (https && (httpPort == httpsPort) && !errors.Has("httpPort") && !errors.Has("httpsPort"))
                errors.Add("httpsPort", "Use a different port from HTTP.");

            if (http3 && !current.Http3 && !SettingsStore.QuicSupported())
                errors.Add("http3", SettingsStore.NoQuicMessage);

            bool selfSigned = body.Certificate switch
            {
                FileCertificate => false,
                SelfSignedCertificate => true,
                _ => InvalidCertificate(body.Certificate, errors),
            };

            string? path = string.IsNullOrWhiteSpace(body.CertificatePath) ? null : body.CertificatePath.Trim();
            if (selfSigned)
            {
                path = null;
            }
            else if (path is not null)
            {
                if ((path.Length > FieldErrors.MaxTextLength) || !CertificateFiles.HasExtension(path))
                    errors.Add("certificatePath", CertificateFiles.PathMessage);
            }
            else if (https && !errors.Has("certificate"))
            {
                errors.Add("certificatePath", "Enter the certificate file HTTPS serves, or pick a self-signed one.");
            }

            if (body.CertificatePassword?.Length > FieldErrors.MaxTextLength)
                errors.Add("certificatePassword", "Use at most 255 characters.");

            if (errors.Any)
                return errors.ToProblem();

            ConsoleSettings next = new(
                addresses,
                httpPort,
                https,
                httpsPort,
                selfSigned,
                path,
                redirectHttp,
                http3,
                trustedProxies,
                realIpHeader,
                frameAncestors
            );

            if (FirstUnavailable(next, _store.Host.WebServiceEndPoints) is IPEndPoint taken)
            {
                string field = (taken.Port == httpPort) && (httpPort != current.HttpPort) ? "httpPort"
                    : (taken.Port == httpsPort) && (httpsPort != current.HttpsPort) ? "httpsPort"
                    : "listenAddresses";
                string message = "Porter can't listen on " + taken
                    + ". Another program holds it, or the address isn't on this host.";

                return ApiProblem.PortInUse(message, new Dictionary<string, string[]> { [field] = [message] });
            }

            if (_store.Host.ApplyConsoleSettings(next, body.CertificatePassword) is string problem)
            {
                errors.Add("certificatePath", problem);
                return errors.ToProblem();
            }

            await _store.SavedAsync(context, "Web console");
            return ApiJson.Ok(Describe(_store.Host.ConsoleSettings));
        }
        finally
        {
            _store.Gate.Release();
        }
    }

    private static ConsoleSettingsResponse Describe(ConsoleSettingsState state)
    {
        ConsoleSettings settings = state.Settings;
        X509Certificate2? certificate = state.Certificate;

        return new ConsoleSettingsResponse(
            [.. settings.ListenAddresses.Select(static address => address.ToString())],
            settings.HttpPort,
            settings.Https,
            settings.HttpsPort,
            settings.SelfSigned ? SelfSignedCertificate : FileCertificate,
            settings.CertificatePath,
            state.CertificatePasswordSet,
            certificate is null
                ? null
                : new CertificateResponse(certificate.Subject, certificate.Issuer, certificate.NotAfter),
            settings.RedirectHttp,
            settings.Http3,
            [.. settings.TrustedProxies.Select(static entry => entry.ToString())],
            settings.RealIpHeader,
            settings.FrameAncestors
        );
    }

    private static bool InvalidCertificate(string? value, FieldErrors errors)
    {
        errors.Add("certificate", value is null ? FieldErrors.Required : "Must be file or selfSigned.");
        return false;
    }

    /// <summary>IP addresses such as 0.0.0.0, ::, or 192.168.1.2, at least one, without duplicates.</summary>
    private static List<IPAddress> ReadAddresses(IReadOnlyList<string?>? values, FieldErrors errors)
    {
        const string Field = "listenAddresses";
        List<IPAddress> addresses = errors.List<IPAddress>(
            values,
            Field,
            static (string text, [NotNullWhen(true)] out IPAddress? address) => IPAddress.TryParse(text, out address),
            "isn't an IP address, such as 0.0.0.0, ::, or 192.168.1.2."
        );

        if (!errors.Has(Field) && (addresses.Count == 0))
            errors.Add(Field, "List at least one address. Use 0.0.0.0 and :: for every address on this host.");

        return [.. addresses.Distinct()];
    }

    /// <summary>
    /// A CSP frame-ancestors source list: <c>'none'</c> alone, or <c>'self'</c>, schemes such as <c>https:</c>, and
    /// hosts such as <c>https://grafana.home</c> or <c>*.home</c>. Anything else is refused, so the value can't end
    /// the directive and add another to the console's policy.
    /// </summary>
    private static string ReadFrameAncestors(string? value, FieldErrors errors)
    {
        const string Field = "frameAncestors";
        string[] sources = (value ?? "").Split(
            [' ', '\t'],
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries
        );
        string joined = string.Join(' ', sources);

        if (sources.Length == 0)
        {
            errors.Add(Field, FieldErrors.Required + " 'none' lets no page frame the console.");
            return joined;
        }

        if (joined.Length > FieldErrors.MaxTextLength)
        {
            errors.Add(Field, "Use at most 255 characters.");
            return joined;
        }

        foreach (string source in sources)
        {
            if (source.Equals("'none'", StringComparison.OrdinalIgnoreCase))
            {
                if (sources.Length > 1)
                    errors.Add(Field, "'none' goes alone.");
            }
            else if (!source.Equals("'self'", StringComparison.OrdinalIgnoreCase) && !SchemeSource().IsMatch(source)
                && !HostSource().IsMatch(source))
            {
                errors.Add(
                    Field,
                    "'" + FieldErrors.Shorten(source) + "' isn't a source, such as 'self' or https://grafana.home."
                );
            }
        }

        return joined;
    }

    /// <summary>
    /// The first new end point the console would listen on that no listener of its own holds and that can't be
    /// bound: TCP for HTTP and HTTPS, and UDP for HTTP/3.
    /// </summary>
    private static IPEndPoint? FirstUnavailable(ConsoleSettings next, IReadOnlyList<IPEndPoint> held)
    {
        foreach (IPAddress address in next.ListenAddresses)
        {
            IPEndPoint http = new(address, next.HttpPort);
            if (!Bindable(http, ProtocolType.Tcp, held))
                return http;

            if (!next.Https)
                continue;

            IPEndPoint https = new(address, next.HttpsPort);
            if (!Bindable(https, ProtocolType.Tcp, held) || (next.Http3 && !Bindable(https, ProtocolType.Udp, held)))
                return https;
        }

        return null;
    }

    private static bool Bindable(IPEndPoint endPoint, ProtocolType protocol, IReadOnlyList<IPEndPoint> held)
    {
        if (held.Any(listener => ListenEndPoints.Overlaps(listener, endPoint)))
            return true;

        SocketType socketType = protocol == ProtocolType.Udp ? SocketType.Dgram : SocketType.Stream;
        return ListenEndPoints.CanBind(endPoint, socketType, protocol);
    }

    [GeneratedRegex("^[A-Za-z][A-Za-z0-9+.-]*:$", RegexOptions.CultureInvariant)]
    private static partial Regex SchemeSource();

    [GeneratedRegex(
        """
        ^(?:[A-Za-z][A-Za-z0-9+.-]*://)?
        (?:\*|(?:\*\.)?[A-Za-z0-9-]+(?:\.[A-Za-z0-9-]+)*)
        (?::(?:[0-9]{1,5}|\*))?
        (?:/[A-Za-z0-9._~!$&()*+=:@%/-]*)?$
        """,
        RegexOptions.CultureInvariant | RegexOptions.IgnorePatternWhitespace
    )]
    private static partial Regex HostSource();
}
