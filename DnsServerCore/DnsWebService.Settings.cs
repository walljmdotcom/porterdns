#nullable enable

using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using DnsServerCore.Settings;

namespace DnsServerCore;

/// <summary>How the console's settings, upstream's webservice.config, reach porter.db and come back.</summary>
public sealed partial class DnsWebService
{
    const string WebServiceTlsCertificateName = "Web Service TLS certificate";
    const string SelfSignedCertificateFileName = "self-signed-cert.pfx";
    const string OldSelfSignedCertificateFileName = "cert.pfx";

    /// <summary>
    /// Writes every setting to porter.db before returning, so a change the caller reports done survives a restart.
    /// </summary>
    /// <exception cref="InvalidOperationException">The web service isn't running.</exception>
    internal Task SaveSettingsAsync() =>
        _settings?.SaveAsync() ?? throw new InvalidOperationException("The web service isn't running.");

    /// <summary>Writes every setting to porter.db within a few seconds, for a change no request waits on.</summary>
    internal void SaveSettingsSoon() => _settings?.SaveSoon();

    private async Task DisposeSettingsAsync()
    {
        if (_settings is SettingsStorage settings)
        {
            _settings = null;
            await settings.DisposeAsync();
        }
    }

    /// <summary>
    /// Takes a first start's console settings: upstream's webservice.config when there is one, or the defaults and
    /// the DNS_SERVER_WEB_SERVICE_* variables when <paramref name="webServiceConfig"/> is null. The certificate file
    /// the settings name, and a self-signed certificate upstream made, are read once; they load in
    /// <see cref="LoadConsoleCertificates"/>.
    /// </summary>
    internal void ImportConsoleConfig(Stream? webServiceConfig)
    {
        if (webServiceConfig is null)
            ApplyDefaultConsoleSettings();
        else
            ReadConfigFrom(webServiceConfig);

        ReadConsoleCertificateFile();
        ReadSelfSignedCertificateFile();
    }

    /// <summary>Replaces the console settings with a backup's webservice.config and loads its certificate.</summary>
    internal void RestoreConsoleConfig(Stream webServiceConfig)
    {
        ReadConfigFrom(webServiceConfig);
        ReadConsoleCertificateFile();
        LoadConsoleCertificates(fromPorterDb: false);
    }

    /// <summary>Writes the console settings in webservice.config's format, for a backup.</summary>
    internal void WriteConsoleBackupTo(Stream s) => WriteConfigTo(s);

    /// <summary>Every setting webservice.config held, and the console's certificates.</summary>
    internal StoredConsoleSettings CaptureConsoleSettings() =>
        new(
            new ConsoleSettingsRow(
                _webServiceHttpPort,
                _webServiceTlsPort,
                _webServiceEnableHttpUnixSocket,
                _webServiceHttpUnixSocket,
                _webServiceEnableTlsUnixSocket,
                _webServiceTlsUnixSocket,
                _webServiceEnableTls,
                _webServiceEnableHttp3,
                _webServiceHttpToTlsRedirect,
                _webServiceUseSelfSignedTlsCertificate,
                _webServiceTlsCertificatePath,
                _webServiceTlsCertificatePassword,
                _webServiceRealIpHeader,
                _webServiceCspFrameAncestorsHeader
            ),
            [.. _webServiceLocalAddresses.Select(static (address, i) => new AddressRow(i, address))],
            StoredSettings.AccessList(_webServiceReverseProxyAddresses),
            _webServiceTlsCertificate,
            _selfSignedTlsCertificate
        );

    /// <summary>
    /// Replaces the console settings with what porter.db holds, as reading webservice.config would. The certificates
    /// load in <see cref="LoadConsoleCertificates"/>.
    /// </summary>
    internal void LoadConsoleSettings(StoredConsoleSettings settings)
    {
        ConsoleSettingsRow row = settings.Console;

        _webServiceHttpPort = checked((int)row.HttpPort);
        _webServiceTlsPort = checked((int)row.HttpsPort);
        _webServiceLocalAddresses = settings.ListenAddresses.Count > 0
            ? [.. settings.ListenAddresses.Select(static address => address.Address)]
            : [IPAddress.Any, IPAddress.IPv6Any];
        _webServiceEnableHttpUnixSocket = row.HttpUnixSocketEnabled;
        _webServiceHttpUnixSocket = row.HttpUnixSocket;
        _webServiceEnableTlsUnixSocket = row.HttpsUnixSocketEnabled;
        _webServiceTlsUnixSocket = row.HttpsUnixSocket;
        _webServiceEnableTls = row.Https;
        _webServiceEnableHttp3 = row.Http3;
        _webServiceHttpToTlsRedirect = row.RedirectHttp;
        _webServiceUseSelfSignedTlsCertificate = row.SelfSigned;
        _webServiceReverseProxyAddresses = StoredSettings.AccessList(settings.TrustedProxies);
        _webServiceTlsCertificatePath = row.CertificatePath;
        _webServiceTlsCertificatePassword = row.CertificatePassword;
        _webServiceRealIpHeader = row.RealIpHeader;
        _webServiceCspFrameAncestorsHeader = row.FrameAncestors;

        _webServiceTlsCertificate = settings.Certificate;
        _selfSignedTlsCertificate = settings.SelfSignedCertificate;
    }

    /// <summary>
    /// Loads the stored certificate for the certificate path and watches the file for a renewal, then loads or makes
    /// the self-signed one when the settings ask for it. Runs after the DNS settings load, since a self-signed
    /// certificate names the server.
    /// </summary>
    /// <param name="fromPorterDb">Whether the stored certificate came from porter.db, for the log.</param>
    /// <returns>Whether a self-signed certificate was made, which porter.db doesn't hold yet.</returns>
    internal bool LoadConsoleCertificates(bool fromPorterDb)
    {
        string? source = fromPorterDb
            ? "porter.db, as read from " + _webServiceTlsCertificatePath
            : _log.ConvertToAbsolutePath(_webServiceTlsCertificatePath);

        if (_webServiceTlsCertificatePath is null)
        {
            StopTlsCertificateUpdateTimer();
        }
        else
        {
            if (_webServiceTlsCertificate is null)
            {
                _log.Write(
                    "Web Service has no stored TLS certificate for '" + _webServiceTlsCertificatePath
                    + "', and loads the file once it can be read."
                );
            }
            else
            {
                try
                {
                    LoadWebServiceTlsCertificate(_webServiceTlsCertificate, _webServiceTlsCertificatePassword, source);
                }
                catch (Exception ex)
                {
                    _log.Write(
                        "DNS Server encountered an error while loading Web Service TLS certificate: " + source,
                        ex
                    );
                }
            }

            StartTlsCertificateUpdateTimer();
        }

        return CheckAndLoadSelfSignedCertificate(false, false);
    }

    /// <summary>
    /// Reads the file the certificate path names, once, so porter.db can keep what it held. A file that can't be
    /// read leaves no stored certificate.
    /// </summary>
    private void ReadConsoleCertificateFile()
    {
        _webServiceTlsCertificate = null;

        if (_webServiceTlsCertificatePath is null)
            return;

        string path = _log.ConvertToAbsolutePath(_webServiceTlsCertificatePath);
        try
        {
            _webServiceTlsCertificate = StoredCertificate.ReadFile(path, WebServiceTlsCertificateName);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
        {
            _log.Write("DNS Server encountered an error while reading Web Service TLS certificate: " + path, ex);
        }
    }

    /// <summary>
    /// Reads the self-signed certificate upstream kept in the config folder, under its current name or the one
    /// before it, so the console keeps presenting the certificate browsers were told to trust.
    /// </summary>
    private void ReadSelfSignedCertificateFile()
    {
        _selfSignedTlsCertificate = null;

        if (!_webServiceUseSelfSignedTlsCertificate)
            return;

        string file = Path.Combine(_configFolder, SelfSignedCertificateFileName);
        string oldFile = Path.Combine(_configFolder, OldSelfSignedCertificateFileName);
        StringComparison comparison = Environment.OSVersion.Platform == PlatformID.Win32NT
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        if (!File.Exists(file) && File.Exists(oldFile)
            && !oldFile.Equals(_log.ConvertToAbsolutePath(_webServiceTlsCertificatePath), comparison))
        {
            file = oldFile;
        }

        if (!File.Exists(file))
            return;

        try
        {
            _selfSignedTlsCertificate = new StoredCertificate(File.ReadAllBytes(file), null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.Write(
                "DNS Server encountered an error while reading the self signed Web Service TLS certificate: " + file,
                ex
            );
        }
    }
}
