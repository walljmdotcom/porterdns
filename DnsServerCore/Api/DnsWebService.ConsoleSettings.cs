#nullable enable

using System;
using System.Collections.Generic;
using System.Net;
using System.Threading;
using DnsServerCore.Api;
using DnsServerCore.Settings;
using TechnitiumLibrary;
using TechnitiumLibrary.Net;

namespace DnsServerCore;

public sealed partial class DnsWebService
{
    ConsoleSettingsState IApiHost.ConsoleSettings =>
        new(
            new ConsoleSettings(
                _webServiceLocalAddresses,
                _webServiceHttpPort,
                _webServiceEnableTls,
                _webServiceTlsPort,
                _webServiceUseSelfSignedTlsCertificate,
                _webServiceTlsCertificatePath,
                _webServiceHttpToTlsRedirect,
                _webServiceEnableHttp3,
                [.. _webServiceReverseProxyAddresses ?? []],
                _webServiceRealIpHeader,
                _webServiceCspFrameAncestorsHeader
            ),
            !string.IsNullOrEmpty(_webServiceTlsCertificatePassword),
            _webServiceSslServerAuthenticationOptions?.ServerCertificateContext?.TargetCertificate
        );

    IReadOnlyList<IPEndPoint> IApiHost.WebServiceEndPoints
    {
        get
        {
            List<IPEndPoint> held = [];

            if (_webService is not null)
            {
                bool tls = _webServiceEnableTls && (_webServiceSslServerAuthenticationOptions is not null);
                foreach (IPAddress address in _webServiceLocalAddresses)
                {
                    held.Add(new IPEndPoint(address, _webServiceHttpPort));

                    if (tls)
                        held.Add(new IPEndPoint(address, _webServiceTlsPort));
                }
            }

            if (Volatile.Read(ref _formerWebService) is FormerWebService former)
            {
                foreach (WebServiceEndPoint endPoint in former.EndPoints)
                    held.Add(new IPEndPoint(endPoint.Address, endPoint.Port));
            }

            return held;
        }
    }

    string? IApiHost.ApplyConsoleSettings(ConsoleSettings settings, string? certificatePassword)
    {
        IReadOnlyList<IPAddress> oldAddresses = _webServiceLocalAddresses;
        int oldHttpPort = _webServiceHttpPort;
        int oldTlsPort = _webServiceTlsPort;
        bool oldTls = _webServiceEnableTls;
        bool oldHttp3 = _webServiceEnableHttp3;
        bool oldRedirect = _webServiceHttpToTlsRedirect;
        bool hadCertificate = _webServiceSslServerAuthenticationOptions is not null;

        // The certificate's protocol list names HTTP/3 only when it is on as the certificate loads.
        _webServiceEnableHttp3 = settings.Http3;

        if (settings.CertificatePath is string path)
        {
            string? password = certificatePassword ?? _webServiceTlsCertificatePassword;
            bool same = string.Equals(path, _webServiceTlsCertificatePath, StringComparison.Ordinal)
                && (password == _webServiceTlsCertificatePassword) && hadCertificate;

            // A new path or password reads the file; the same one loads again from porter.db, so HTTP/3 can change
            // after the file is gone.
            string? problem = null;
            if (!same)
            {
                problem = CertificateFiles.Load(
                    _log.ConvertToAbsolutePath(path),
                    () => SetWebServiceTlsCertificate(path, password)
                );
            }
            else if ((oldHttp3 != settings.Http3) && (_webServiceTlsCertificate is StoredCertificate stored))
            {
                problem = CertificateFiles.Open(
                    () => LoadWebServiceTlsCertificate(stored, password, "porter.db, as read from " + path)
                );
            }

            if (problem is not null)
            {
                _webServiceEnableHttp3 = oldHttp3;
                return problem;
            }
        }
        else if ((_webServiceTlsCertificatePath is not null) || !settings.SelfSigned)
        {
            RemoveWebServiceTlsCertificate();
        }

        IReadOnlyList<IPAddress> addresses = WebUtilities.GetValidKestrelLocalAddresses(settings.ListenAddresses);
        bool addressesChanged = !addresses.HasSameItems(oldAddresses);

        _webServiceLocalAddresses = addresses;
        _webServiceHttpPort = settings.HttpPort;
        _webServiceTlsPort = settings.HttpsPort;
        _webServiceEnableTls = settings.Https;
        _webServiceHttpToTlsRedirect = settings.RedirectHttp;
        _webServiceUseSelfSignedTlsCertificate = settings.SelfSigned;
        _webServiceReverseProxyAddresses = settings.TrustedProxies.Count == 0 ? null : settings.TrustedProxies;
        _webServiceRealIpHeader = settings.RealIpHeader;
        _webServiceCspFrameAncestorsHeader = settings.FrameAncestors;

        // A self-signed certificate names the listen addresses, so it is made again when they change.
        CheckAndLoadSelfSignedCertificate(settings.SelfSigned && addressesChanged, false);

        bool hasCertificate = _webServiceSslServerAuthenticationOptions is not null;
        bool restart = addressesChanged || (oldHttpPort != settings.HttpPort) || (oldTls != settings.Https)
            || (settings.Https && ((oldTlsPort != settings.HttpsPort) || (oldHttp3 != settings.Http3)
                || (oldRedirect != settings.RedirectHttp) || (hadCertificate != hasCertificate)));

        if (restart)
            RestartService(false, true, oldAddresses, oldHttpPort, oldTlsPort);

        return null;
    }
}
