/*
Technitium DNS Server
Copyright (C) 2026  Shreyas Zare (shreyas@technitium.com)

This program is free software: you can redistribute it and/or modify
it under the terms of the GNU General Public License as published by
the Free Software Foundation, either version 3 of the License, or
(at your option) any later version.

This program is distributed in the hope that it will be useful,
but WITHOUT ANY WARRANTY; without even the implied warranty of
MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
GNU General Public License for more details.

You should have received a copy of the GNU General Public License
along with this program.  If not, see <http://www.gnu.org/licenses/>.

*/

using DnsServerCore.Api;
using DnsServerCore.Auth;
using DnsServerCore.Data;
using DnsServerCore.Dhcp;
using DnsServerCore.Dns;
using DnsServerCore.Dns.Applications;
using DnsServerCore.Dns.Zones;
using DnsServerCore.Settings;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.BearerToken;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.ResponseCompression;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Primitives;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using TechnitiumLibrary;
using TechnitiumLibrary.IO;
using TechnitiumLibrary.Net;
using TechnitiumLibrary.Net.Dns;
using TechnitiumLibrary.Net.Dns.ClientConnection;
using TechnitiumLibrary.Net.Dns.ResourceRecords;
using TechnitiumLibrary.Net.Http.Client;

namespace DnsServerCore
{
    public sealed partial class DnsWebService : IAsyncDisposable, IDisposable
    {
        #region variables

        readonly static char[] commaSeparator = new char[] { ',' };
        static readonly IPEndPoint IPENDPOINT_ANY_0 = new IPEndPoint(IPAddress.Any, 0);

        readonly Version _currentVersion;
        readonly DateTime _uptimestamp = DateTime.UtcNow;
        readonly string _appFolder;
        readonly string _configFolder;

        readonly LogManager _log;
        readonly AuthManager _authManager;
        readonly ApiEvents _apiEvents;

        readonly WebServiceApi _api;
        readonly WebServiceDashboardApi _dashboardApi;
        readonly WebServiceZonesApi _zonesApi;
        readonly WebServiceOtherZonesApi _otherZonesApi;
        readonly WebServiceAppsApi _appsApi;
        readonly WebServiceSettingsApi _settingsApi;
        readonly WebServiceDhcpApi _dhcpApi;
        readonly WebServiceAuthApi _authApi;
        readonly WebServiceLogsApi _logsApi;

        WebApplication _webService;
        HttpClientNetworkHandler _ssoHttpHandler;
        HttpClient _ssoHttpClient;

        DnsServer _dnsServer;
        DhcpServer _dhcpServer;

        //web service
        int _webServiceHttpPort = 5380;
        int _webServiceTlsPort = 53443;

        IReadOnlyList<IPAddress> _webServiceLocalAddresses = [IPAddress.Any, IPAddress.IPv6Any];

        bool _webServiceEnableHttpUnixSocket;
        string _webServiceHttpUnixSocket;

        bool _webServiceEnableTlsUnixSocket;
        string _webServiceTlsUnixSocket;

        bool _webServiceEnableTls;
        bool _webServiceEnableHttp3;
        bool _webServiceHttpToTlsRedirect;
        bool _webServiceUseSelfSignedTlsCertificate;

        IReadOnlyCollection<NetworkAccessControl> _webServiceReverseProxyAddresses =
            [
                new NetworkAccessControl(IPAddress.Parse("127.0.0.0"), 8),
                new NetworkAccessControl(IPAddress.Parse("10.0.0.0"), 8),
                new NetworkAccessControl(IPAddress.Parse("100.64.0.0"), 10),
                new NetworkAccessControl(IPAddress.Parse("169.254.0.0"), 16),
                new NetworkAccessControl(IPAddress.Parse("172.16.0.0"), 12),
                new NetworkAccessControl(IPAddress.Parse("192.168.0.0"), 16),
                new NetworkAccessControl(IPAddress.Parse("2000::"), 3, true),
                new NetworkAccessControl(IPAddress.IPv6Any, 0)
            ];

        string _webServiceTlsCertificatePath;
        string _webServiceTlsCertificatePassword;
        string _webServiceRealIpHeader = "X-Real-IP";
        string _webServiceCspFrameAncestorsHeader = "'none'";

        Timer _tlsCertificateUpdateTimer;
        const int TLS_CERTIFICATE_UPDATE_TIMER_INITIAL_INTERVAL = 60000;
        const int TLS_CERTIFICATE_UPDATE_TIMER_INTERVAL = 60000;

        StoredCertificate _webServiceTlsCertificate;
        StoredCertificate _selfSignedTlsCertificate;
        SslServerAuthenticationOptions _webServiceSslServerAuthenticationOptions;

        bool _ssoEnabled;

        SettingsStorage _settings;

        bool _isRunning;

        #endregion

        #region constructor

        public DnsWebService(bool isPortableApp, string configFolder = null)
        {
            Assembly assembly = Assembly.GetExecutingAssembly();

            _currentVersion = assembly.GetName().Version;
            _appFolder = Path.GetDirectoryName(assembly.Location);

            if (configFolder is null)
                _configFolder = Path.Combine(_appFolder, "config");
            else
                _configFolder = Path.GetFullPath(configFolder);

            Directory.CreateDirectory(_configFolder);
            Directory.CreateDirectory(Path.Combine(_configFolder, "blocklists"));

            _log = new LogManager(isPortableApp, _configFolder);
            _authManager = new AuthManager(_configFolder, _log);
            _apiEvents = new ApiEvents(_authManager);

            _api = new WebServiceApi(this);
            _dashboardApi = new WebServiceDashboardApi(this);
            _zonesApi = new WebServiceZonesApi(this);
            _otherZonesApi = new WebServiceOtherZonesApi(this);
            _appsApi = new WebServiceAppsApi(this);
            _settingsApi = new WebServiceSettingsApi(this);
            _dhcpApi = new WebServiceDhcpApi(this);
            _authApi = new WebServiceAuthApi(this);
            _logsApi = new WebServiceLogsApi(this);
        }

        #endregion

        #region IDisposable

        bool _disposed;

        public async ValueTask DisposeAsync()
        {
            if (_disposed)
                return;

            StopTlsCertificateUpdateTimer();

            await StopAsync();

            // A start that failed after the settings opened leaves them open.
            await DisposeSettingsAsync();

            if (_authManager is not null)
                await _authManager.DisposeAsync();

            if (_log is not null)
                await _log.DisposeAsync();

            _disposed = true;
        }

        public void Dispose()
        {
            DisposeAsync().Sync();
        }

        #endregion

        #region config

        /// <summary>Takes the settings a first start with no webservice.config uses: defaults and DNS_SERVER_* variables.</summary>
        private void ApplyDefaultConsoleSettings()
        {
            //web service
            string strWebServiceLocalAddresses = Environment.GetEnvironmentVariable("DNS_SERVER_WEB_SERVICE_LOCAL_ADDRESSES");
            if (!string.IsNullOrEmpty(strWebServiceLocalAddresses))
                _webServiceLocalAddresses = strWebServiceLocalAddresses.Split(IPAddress.Parse, commaSeparator);

            string strWebServiceHttpPort = Environment.GetEnvironmentVariable("DNS_SERVER_WEB_SERVICE_HTTP_PORT");
            if (!string.IsNullOrEmpty(strWebServiceHttpPort))
                _webServiceHttpPort = int.Parse(strWebServiceHttpPort);

            string webServiceTlsPort = Environment.GetEnvironmentVariable("DNS_SERVER_WEB_SERVICE_HTTPS_PORT");
            if (!string.IsNullOrEmpty(webServiceTlsPort))
                _webServiceTlsPort = int.Parse(webServiceTlsPort);

            UdpClientConnection.SocketPoolExcludedPorts = [(ushort)_webServiceTlsPort];

            string webServiceEnableTls = Environment.GetEnvironmentVariable("DNS_SERVER_WEB_SERVICE_ENABLE_HTTPS");
            if (!string.IsNullOrEmpty(webServiceEnableTls))
                _webServiceEnableTls = bool.Parse(webServiceEnableTls);

            string webServiceTlsCertificatePassword = Environment.GetEnvironmentVariable("DNS_SERVER_WEB_SERVICE_TLS_CERTIFICATE_PASSWORD");
            if (!string.IsNullOrEmpty(webServiceTlsCertificatePassword))
                _webServiceTlsCertificatePassword = webServiceTlsCertificatePassword;

            string webServiceTlsCertificatePath = Environment.GetEnvironmentVariable("DNS_SERVER_WEB_SERVICE_TLS_CERTIFICATE_PATH");
            if (!string.IsNullOrEmpty(webServiceTlsCertificatePath))
                _webServiceTlsCertificatePath = webServiceTlsCertificatePath;

            // The certificates load once the DNS settings have, so a self-signed one is made for the server name.
            string webServiceUseSelfSignedTlsCertificate = Environment.GetEnvironmentVariable("DNS_SERVER_WEB_SERVICE_USE_SELF_SIGNED_CERT");
            if (!string.IsNullOrEmpty(webServiceUseSelfSignedTlsCertificate))
                _webServiceUseSelfSignedTlsCertificate = bool.Parse(webServiceUseSelfSignedTlsCertificate);

            string webServiceHttpToTlsRedirect = Environment.GetEnvironmentVariable("DNS_SERVER_WEB_SERVICE_HTTP_TO_TLS_REDIRECT");
            if (!string.IsNullOrEmpty(webServiceHttpToTlsRedirect))
                _webServiceHttpToTlsRedirect = bool.Parse(webServiceHttpToTlsRedirect);

            string webServiceReverseProxyAddresses = Environment.GetEnvironmentVariable("DNS_SERVER_WEB_SERVICE_REVERSE_PROXY_ADDRESSES");
            if (!string.IsNullOrEmpty(webServiceReverseProxyAddresses))
                _webServiceReverseProxyAddresses = webServiceReverseProxyAddresses.Split(NetworkAccessControl.Parse, ',');
        }

        private async Task CreateForwarderZoneToDisableDnssecForNTPAsync()
        {
            if (Environment.OSVersion.Platform == PlatformID.Unix)
            {
                //adding Negative Trust Anchor (NTA) for ntp.org so that systems with no real-time clock can sync time
                string ntpDomain = "ntp.org";
                string fwdRecordComments = "Negative Trust Anchor for ntp.org to allow systems with no real-time clock to sync time.";

                if (_dnsServer.AuthZoneManager.CreateForwarderZone(ntpDomain, DnsTransportProtocol.Udp, "this-server", false, DnsForwarderRecordProxyType.DefaultProxy, null, 0, null, null, fwdRecordComments) is not null)
                {
                    await _dnsServer.AuthZoneManager.SaveZoneAsync(ntpDomain);

                    //set permissions
                    _authManager.SetPermission(PermissionSection.Zones, ntpDomain, _authManager.GetGroup(Group.ADMINISTRATORS), PermissionFlag.ViewModifyDelete);
                    _authManager.SetPermission(PermissionSection.Zones, ntpDomain, _authManager.GetGroup(Group.DNS_ADMINISTRATORS), PermissionFlag.ViewModifyDelete);
                    _authManager.SaveSoon();
                }
            }
        }

        private async Task InspectAndFixZonePermissionsAsync()
        {
            Permission permission = _authManager.GetPermission(PermissionSection.Zones);
            if (permission is null)
                throw new DnsWebServiceException("Failed to read 'Zones' permissions: porter.db's auth data is probably damaged.");

            bool saveConfig = false;

            IReadOnlyDictionary<string, Permission> subItemPermissions = permission.SubItemPermissions;

            //remove ghost permissions
            foreach (KeyValuePair<string, Permission> subItemPermission in subItemPermissions)
            {
                string zoneName = subItemPermission.Key;

                if (_dnsServer.AuthZoneManager.GetAuthZoneInfo(zoneName) is null)
                {
                    permission.RemoveAllSubItemPermissions(zoneName); //no such zone exists; remove permissions
                    saveConfig = true;
                }
            }

            //add missing admin permissions
            IReadOnlyList<AuthZoneInfo> zones = _dnsServer.AuthZoneManager.GetAllZones();
            Group admins = _authManager.GetGroup(Group.ADMINISTRATORS);
            if (admins is null)
                throw new DnsWebServiceException("Failed to find 'Administrators' group: porter.db's auth data is probably damaged.");

            Group dnsAdmins = _authManager.GetGroup(Group.DNS_ADMINISTRATORS);
            if (dnsAdmins is null)
                throw new DnsWebServiceException("Failed to find 'DNS Administrators' group: porter.db's auth data is probably damaged.");

            foreach (AuthZoneInfo zone in zones)
            {
                Permission zonePermission = _authManager.GetPermission(PermissionSection.Zones, zone.Name);

                if ((zonePermission is null) || !zonePermission.GroupPermissions.TryGetValue(admins, out PermissionFlag adminsPermission) || (adminsPermission != PermissionFlag.ViewModifyDelete))
                {
                    _authManager.SetPermission(PermissionSection.Zones, zone.Name, admins, PermissionFlag.ViewModifyDelete);
                    saveConfig = true;
                }

                if ((zonePermission is null) || !zonePermission.GroupPermissions.TryGetValue(dnsAdmins, out PermissionFlag dnsAdminsPermission) || (dnsAdminsPermission != PermissionFlag.ViewModifyDelete))
                {
                    _authManager.SetPermission(PermissionSection.Zones, zone.Name, dnsAdmins, PermissionFlag.ViewModifyDelete);
                    saveConfig = true;
                }
            }

            if (saveConfig)
                await _authManager.SaveAsync();
        }

        private void ReadConfigFrom(Stream s)
        {
            if (Encoding.ASCII.GetString(s.ReadExactly(2)) != "WC") //format
                throw new InvalidDataException("Web Service config file format is invalid.");

            BinaryReader bR = new BinaryReader(s);

            int version = bR.ReadByte();
            if (version > 4)
                throw new InvalidDataException("Web Service config version not supported.");

            _webServiceHttpPort = bR.ReadInt32();
            _webServiceTlsPort = bR.ReadInt32();

            {
                IPAddress[] webServiceLocalAddresses;

                int count = bR.ReadByte();
                if (count > 0)
                {
                    IPAddress[] localAddresses = new IPAddress[count];

                    for (int i = 0; i < count; i++)
                        localAddresses[i] = IPAddressExtensions.ReadFrom(bR);

                    webServiceLocalAddresses = localAddresses;
                }
                else
                {
                    webServiceLocalAddresses = [IPAddress.Any, IPAddress.IPv6Any];
                }

                _webServiceLocalAddresses = webServiceLocalAddresses;
            }

            if (version >= 3)
            {
                _webServiceEnableHttpUnixSocket = bR.ReadBoolean();

                _webServiceHttpUnixSocket = s.ReadShortString();
                if (_webServiceHttpUnixSocket.Length == 0)
                    _webServiceHttpUnixSocket = null;
            }
            else
            {
                _webServiceEnableHttpUnixSocket = false;
                _webServiceHttpUnixSocket = null;
            }

            if (version >= 4)
            {
                _webServiceEnableTlsUnixSocket = bR.ReadBoolean();

                _webServiceTlsUnixSocket = s.ReadShortString();
                if (_webServiceTlsUnixSocket.Length == 0)
                    _webServiceTlsUnixSocket = null;
            }
            else
            {
                _webServiceEnableTlsUnixSocket = false;
                _webServiceTlsUnixSocket = null;
            }

            _webServiceEnableTls = bR.ReadBoolean();
            _webServiceEnableHttp3 = bR.ReadBoolean();
            _webServiceHttpToTlsRedirect = bR.ReadBoolean();
            _webServiceUseSelfSignedTlsCertificate = bR.ReadBoolean();

            if (version >= 2)
            {
                _webServiceReverseProxyAddresses = AuthZoneInfo.ReadNetworkACLFrom(bR);
            }
            else
            {
                _webServiceReverseProxyAddresses =
                    [
                        new NetworkAccessControl(IPAddress.Parse("127.0.0.0"), 8),
                        new NetworkAccessControl(IPAddress.Parse("10.0.0.0"), 8),
                        new NetworkAccessControl(IPAddress.Parse("100.64.0.0"), 10),
                        new NetworkAccessControl(IPAddress.Parse("169.254.0.0"), 16),
                        new NetworkAccessControl(IPAddress.Parse("172.16.0.0"), 12),
                        new NetworkAccessControl(IPAddress.Parse("192.168.0.0"), 16),
                        new NetworkAccessControl(IPAddress.Parse("2000::"), 3, true),
                        new NetworkAccessControl(IPAddress.IPv6Any, 0)
                    ];
            }

            _webServiceTlsCertificatePath = s.ReadShortString();
            _webServiceTlsCertificatePassword = s.ReadShortString();

            if (_webServiceTlsCertificatePath.Length == 0)
                _webServiceTlsCertificatePath = null;

            _webServiceRealIpHeader = s.ReadShortString();

            if (version >= 3)
                _webServiceCspFrameAncestorsHeader = s.ReadShortString();
            else
                _webServiceCspFrameAncestorsHeader = "'none'";
        }

        private void WriteConfigTo(Stream s)
        {
            BinaryWriter bW = new BinaryWriter(s);

            bW.Write(Encoding.ASCII.GetBytes("WC")); //format
            bW.Write((byte)4); //version

            bW.Write(_webServiceHttpPort);
            bW.Write(_webServiceTlsPort);

            {
                bW.Write(Convert.ToByte(_webServiceLocalAddresses.Count));

                foreach (IPAddress localAddress in _webServiceLocalAddresses)
                    localAddress.WriteTo(bW);
            }

            bW.Write(_webServiceEnableHttpUnixSocket);
            s.WriteShortString(_webServiceHttpUnixSocket ?? "");

            bW.Write(_webServiceEnableTlsUnixSocket);
            s.WriteShortString(_webServiceTlsUnixSocket ?? "");

            bW.Write(_webServiceEnableTls);
            bW.Write(_webServiceEnableHttp3);
            bW.Write(_webServiceHttpToTlsRedirect);
            bW.Write(_webServiceUseSelfSignedTlsCertificate);

            AuthZoneInfo.WriteNetworkACLTo(_webServiceReverseProxyAddresses, bW);

            if (_webServiceTlsCertificatePath is null)
                s.WriteShortString(string.Empty);
            else
                s.WriteShortString(_webServiceTlsCertificatePath);

            if (_webServiceTlsCertificatePassword is null)
                s.WriteShortString(string.Empty);
            else
                s.WriteShortString(_webServiceTlsCertificatePassword);

            s.WriteShortString(_webServiceRealIpHeader);
            s.WriteShortString(_webServiceCspFrameAncestorsHeader);
        }

        #endregion

        #region backup and restore config

        internal async Task BackupConfigAsync(Stream zipStream, bool authConfig, bool webServiceSettings, bool dnsSettings, bool logSettings, bool zones, bool allowedZones, bool blockedZones, bool blockLists, bool apps, bool scopes, bool stats, bool logs)
        {
            await using (ZipArchive backupZip = new ZipArchive(zipStream, ZipArchiveMode.Create, true, Encoding.UTF8))
            {
                if (authConfig)
                {
                    //porter.db holds auth, so the backup gets it in upstream's file formats from memory
                    await using (Stream stream = backupZip.CreateEntry("auth.config").Open())
                    {
                        _authManager.WriteAuthBackupTo(stream);
                    }

                    await using (Stream stream = backupZip.CreateEntry("signin.config").Open())
                    {
                        _authManager.WriteSignInBackupTo(stream);
                    }
                }

                //porter.db holds the settings and certificates, so the backup gets them in upstream's formats from memory
                if (webServiceSettings)
                {
                    await using (Stream stream = backupZip.CreateEntry("webservice.config").Open())
                    {
                        WriteConsoleBackupTo(stream);
                    }

                    await CreateCertificateBackupEntryAsync(backupZip, _webServiceTlsCertificatePath, _webServiceTlsCertificate);
                }

                if (dnsSettings)
                {
                    await using (Stream stream = backupZip.CreateEntry("dns.config").Open())
                    {
                        _dnsServer.WriteBackupTo(stream);
                    }

                    await CreateCertificateBackupEntryAsync(backupZip, _dnsServer.DnsTlsCertificatePath, _dnsServer.StoredTlsCertificate);
                }

                if (logSettings)
                {
                    await using (Stream stream = backupZip.CreateEntry("log.config").Open())
                    {
                        _log.WriteBackupTo(stream);
                    }
                }

                if (zones)
                {
                    //porter.db holds the zones, so the backup gets each in upstream's zone file format from memory
                    foreach ((string name, byte[] bytes) in _dnsServer.AuthZoneManager.BackupZoneFiles())
                    {
                        await using (Stream stream = backupZip.CreateEntry("zones/" + name).Open())
                        {
                            await stream.WriteAsync(bytes);
                        }
                    }
                }

                if (allowedZones)
                {
                    string allowedZonesFile = Path.Combine(_configFolder, "allowed.config");

                    if (File.Exists(allowedZonesFile))
                        backupZip.CreateEntryFromFile(allowedZonesFile, "allowed.config");
                }

                if (blockedZones)
                {
                    string blockedZonesFile = Path.Combine(_configFolder, "blocked.config");

                    if (File.Exists(blockedZonesFile))
                        backupZip.CreateEntryFromFile(blockedZonesFile, "blocked.config");
                }

                if (blockLists)
                {
                    string blockListConfigFile = Path.Combine(_configFolder, "blocklist.config");

                    if (File.Exists(blockListConfigFile))
                        backupZip.CreateEntryFromFile(blockListConfigFile, "blocklist.config");

                    {
                        string[] blockListFiles = Directory.GetFiles(Path.Combine(_configFolder, "blocklists"), "*", SearchOption.TopDirectoryOnly);
                        foreach (string blockListFile in blockListFiles)
                        {
                            string entryName = "blocklists/" + Path.GetFileName(blockListFile);
                            backupZip.CreateEntryFromFile(blockListFile, entryName);
                        }
                    }
                }

                if (apps)
                {
                    {
                        string[] appFiles = Directory.GetFiles(Path.Combine(_configFolder, "apps"), "*", SearchOption.AllDirectories);
                        foreach (string appFile in appFiles)
                        {
                            string entryName = appFile.Substring(_configFolder.Length);

                            if (Path.DirectorySeparatorChar != '/')
                                entryName = entryName.Replace(Path.DirectorySeparatorChar, '/');

                            entryName = entryName.TrimStart('/');

                            await CreateBackupEntryFromSharedFileAsync(backupZip, appFile, entryName);
                        }
                    }
                }

                if (scopes)
                {
                    string[] scopeFiles = Directory.GetFiles(Path.Combine(_configFolder, "scopes"), "*.scope", SearchOption.TopDirectoryOnly);
                    foreach (string scopeFile in scopeFiles)
                    {
                        string entryName = "scopes/" + Path.GetFileName(scopeFile);
                        backupZip.CreateEntryFromFile(scopeFile, entryName);
                    }
                }

                if (stats)
                {
                    string[] hourlyStatsFiles = Directory.GetFiles(Path.Combine(_configFolder, "stats"), "*.stat", SearchOption.TopDirectoryOnly);
                    foreach (string hourlyStatsFile in hourlyStatsFiles)
                    {
                        string entryName = "stats/" + Path.GetFileName(hourlyStatsFile);
                        backupZip.CreateEntryFromFile(hourlyStatsFile, entryName);
                    }

                    string[] dailyStatsFiles = Directory.GetFiles(Path.Combine(_configFolder, "stats"), "*.dstat", SearchOption.TopDirectoryOnly);
                    foreach (string dailyStatsFile in dailyStatsFiles)
                    {
                        string entryName = "stats/" + Path.GetFileName(dailyStatsFile);
                        backupZip.CreateEntryFromFile(dailyStatsFile, entryName);
                    }
                }

                if (logs)
                {
                    string[] logFiles = Directory.GetFiles(_log.LogFolderAbsolutePath, "*.log", SearchOption.TopDirectoryOnly);
                    foreach (string logFile in logFiles)
                    {
                        string entryName = "logs/" + Path.GetFileName(logFile);

                        if (logFile.Equals(_log.CurrentLogFile, StringComparison.OrdinalIgnoreCase))
                        {
                            await CreateBackupEntryFromSharedFileAsync(backupZip, logFile, entryName);
                        }
                        else
                        {
                            backupZip.CreateEntryFromFile(logFile, entryName);
                        }
                    }
                }
            }
        }

        /// <returns>Whether the restored sign-in settings changed how the web service reaches single sign-on.</returns>
        internal async Task<bool> RestoreConfigAsync(Stream zipStream, bool authConfig, bool webServiceSettings, bool dnsSettings, bool logSettings, bool zones, bool allowedZones, bool blockedZones, bool blockLists, bool apps, bool scopes, bool stats, bool logs, bool deleteExistingFiles, UserSession implantSession = null)
        {
            bool signInChanged = false;

            await using (ZipArchive backupZip = new ZipArchive(zipStream, ZipArchiveMode.Read, false, Encoding.UTF8))
            {
                {
                    if (logSettings)
                    {
                        ZipArchiveEntry entry = backupZip.GetEntry("log.config");
                        if (entry is not null)
                        {
                            //dynamically load and apply logger config
                            await using (Stream stream = entry.Open())
                            {
                                _log.RestoreConfig(stream);
                            }
                        }
                    }

                    if (logs)
                    {
                        _log.BulkManipulateLogFiles(async delegate ()
                        {
                            if (deleteExistingFiles)
                            {
                                //delete existing log files
                                string[] logFiles = Directory.GetFiles(_log.LogFolderAbsolutePath, "*.log", SearchOption.TopDirectoryOnly);

                                foreach (string logFile in logFiles)
                                {
                                    try
                                    {
                                        File.Delete(logFile);
                                    }
                                    catch (Exception ex)
                                    {
                                        _log.Write(ex);
                                    }
                                }
                            }

                            //extract log files from backup
                            foreach (ZipArchiveEntry entry in backupZip.Entries)
                            {
                                if (entry.FullName.StartsWith("logs/", StringComparison.Ordinal))
                                {
                                    try
                                    {
                                        await entry.ExtractToFileAsync(Path.Combine(_log.LogFolderAbsolutePath, entry.Name), true);
                                    }
                                    catch (Exception ex)
                                    {
                                        _log.Write(ex);
                                    }
                                }
                            }
                        });
                    }

                    if (authConfig)
                    {
                        ZipArchiveEntry entry = backupZip.GetEntry("auth.config");
                        if (entry is not null)
                        {
                            //dynamically load and apply auth config
                            await using (Stream stream = entry.Open())
                            {
                                signInChanged = await _authManager.RestoreAsync(stream, implantSession);
                            }
                        }

                        ZipArchiveEntry signInEntry = backupZip.GetEntry("signin.config");
                        if (signInEntry is not null)
                        {
                            await using (Stream stream = signInEntry.Open())
                            {
                                await _authManager.RestoreSignInAsync(stream);
                            }
                        }
                    }

                    if (webServiceSettings || dnsSettings)
                    {
                        //extract any certs
                        foreach (ZipArchiveEntry certEntry in backupZip.Entries)
                        {
                            if (certEntry.FullName.StartsWith("apps/", StringComparison.Ordinal))
                                continue;

                            if (certEntry.FullName.EndsWith(".pfx", StringComparison.OrdinalIgnoreCase) || certEntry.FullName.EndsWith(".p12", StringComparison.OrdinalIgnoreCase))
                            {
                                try
                                {
                                    string certFile = Path.GetFullPath(Path.Combine(_configFolder, certEntry.FullName));
                                    if (!certFile.StartsWith(_configFolder.TrimEnd(['/', '\\']) + Path.DirectorySeparatorChar, Environment.OSVersion.Platform == PlatformID.Win32NT ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                                        throw new IOException("Extracting Zip entry would have resulted in a file outside the specified destination directory.");

                                    Directory.CreateDirectory(Path.GetDirectoryName(certFile));

                                    await certEntry.ExtractToFileAsync(certFile, true);
                                }
                                catch (Exception ex)
                                {
                                    _log.Write(ex);
                                }
                            }
                        }
                    }

                    if (webServiceSettings)
                    {
                        ZipArchiveEntry entry = backupZip.GetEntry("webservice.config");
                        if (entry is not null)
                        {
                            //dynamically load and apply web service config
                            await using (Stream stream = entry.Open())
                            {
                                RestoreConsoleConfig(stream);
                            }
                        }
                    }

                    if (dnsSettings)
                    {
                        ZipArchiveEntry entry = backupZip.GetEntry("dns.config");
                        if (entry is not null)
                        {
                            //dynamically load and apply DNS settings config
                            await using (Stream stream = entry.Open())
                            {
                                _dnsServer.ReadConfig(stream);
                            }
                        }
                    }

                    if (webServiceSettings || dnsSettings || logSettings)
                        await SaveSettingsAsync();

                    if (zones)
                    {
                        //porter.db holds the zones, so the backup's zone files are read into memory and written there
                        List<(string Name, byte[] Bytes)> zoneFiles = new List<(string Name, byte[] Bytes)>();

                        foreach (ZipArchiveEntry entry in backupZip.Entries)
                        {
                            bool zoneFile = entry.FullName.StartsWith("zones/", StringComparison.Ordinal)
                                && entry.Name.EndsWith(".zone", StringComparison.OrdinalIgnoreCase);

                            if (zoneFile)
                            {
                                try
                                {
                                    using (MemoryStream mS = new MemoryStream())
                                    {
                                        await using (Stream stream = entry.Open())
                                        {
                                            await stream.CopyToAsync(mS);
                                        }

                                        zoneFiles.Add((entry.FullName, mS.ToArray()));
                                    }
                                }
                                catch (Exception ex)
                                {
                                    _log.Write(ex);
                                }
                            }
                        }

                        await _dnsServer.AuthZoneManager.RestoreZonesAsync(zoneFiles, deleteExistingFiles);
                        await InspectAndFixZonePermissionsAsync();
                    }

                    if (allowedZones)
                    {
                        ZipArchiveEntry entry = backupZip.GetEntry("allowed.config");
                        if (entry is not null)
                        {
                            //dynamically load and apply allowed zones config
                            await using (Stream stream = entry.Open())
                            {
                                _dnsServer.AllowedZoneManager.LoadAllowedZone(stream);
                            }
                        }
                    }

                    if (blockedZones)
                    {
                        ZipArchiveEntry entry = backupZip.GetEntry("blocked.config");
                        if (entry is not null)
                        {
                            //dynamically load and apply blocked zones config
                            await using (Stream stream = entry.Open())
                            {
                                _dnsServer.BlockedZoneManager.LoadBlockedZone(stream);
                            }
                        }
                    }

                    if (blockLists)
                    {
                        {
                            if (deleteExistingFiles)
                            {
                                //delete existing block list files
                                string[] blockListFiles = Directory.GetFiles(Path.Combine(_configFolder, "blocklists"), "*", SearchOption.TopDirectoryOnly);

                                foreach (string blockListFile in blockListFiles)
                                {
                                    try
                                    {
                                        File.Delete(blockListFile);
                                    }
                                    catch (Exception ex)
                                    {
                                        _log.Write(ex);
                                    }
                                }
                            }

                            //extract block list files from backup
                            foreach (ZipArchiveEntry entry in backupZip.Entries)
                            {
                                if (entry.FullName.StartsWith("blocklists/", StringComparison.Ordinal))
                                {
                                    try
                                    {
                                        await entry.ExtractToFileAsync(Path.Combine(_configFolder, "blocklists", entry.Name), true);
                                    }
                                    catch (IOException)
                                    {
                                        //ignore since file may be loading in another thread
                                    }
                                    catch (Exception ex)
                                    {
                                        _log.Write(ex);
                                    }
                                }
                            }
                        }

                        ZipArchiveEntry blockListConfigEntry = backupZip.GetEntry("blocklist.config");
                        if (blockListConfigEntry is not null)
                        {
                            //dynamically load and apply block list config
                            await using (Stream stream = blockListConfigEntry.Open())
                            {
                                _dnsServer.BlockListZoneManager.LoadConfig(stream);
                            }
                        }
                    }

                    if (apps)
                    {
                        {
                            //unload apps
                            await _dnsServer.DnsApplicationManager.UnloadAllApplicationsAsync();

                            if (deleteExistingFiles)
                            {
                                //delete existing apps
                                string appFolder = Path.Combine(_configFolder, "apps");
                                if (Directory.Exists(appFolder))
                                {
                                    try
                                    {
                                        Directory.Delete(appFolder, true);
                                    }
                                    catch (Exception ex)
                                    {
                                        _log.Write(ex);
                                    }
                                }

                                //create apps folder
                                Directory.CreateDirectory(appFolder);
                            }

                            //extract apps files from backup
                            foreach (ZipArchiveEntry entry in backupZip.Entries)
                            {
                                if (entry.FullName.StartsWith("apps/", StringComparison.Ordinal))
                                {
                                    string filePath = Path.GetFullPath(Path.Combine(_configFolder, entry.FullName));
                                    if (!filePath.StartsWith(_configFolder.TrimEnd(['/', '\\']) + Path.DirectorySeparatorChar, Environment.OSVersion.Platform == PlatformID.Win32NT ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                                        throw new IOException("Extracting Zip entry would have resulted in a file outside the specified destination directory.");

                                    if ((entry.Length == 0) && (entry.Name.Length == 0) && entry.FullName.EndsWith('/'))
                                    {
                                        //directory entry
                                        Directory.CreateDirectory(filePath);
                                    }
                                    else
                                    {
                                        //file entry
                                        Directory.CreateDirectory(Path.GetDirectoryName(filePath));

                                        try
                                        {
                                            await entry.ExtractToFileAsync(filePath, true);
                                        }
                                        catch (Exception ex)
                                        {
                                            _log.Write(ex);
                                        }
                                    }
                                }
                            }

                            //reload apps
                            await _dnsServer.DnsApplicationManager.LoadAllApplicationsAsync();
                        }
                    }

                    if (scopes)
                    {
                        //stop dhcp server
                        _dhcpServer.Stop();

                        try
                        {
                            if (deleteExistingFiles)
                            {
                                //delete existing scope files
                                string[] scopeFiles = Directory.GetFiles(Path.Combine(_configFolder, "scopes"), "*.scope", SearchOption.TopDirectoryOnly);

                                foreach (string scopeFile in scopeFiles)
                                {
                                    try
                                    {
                                        File.Delete(scopeFile);
                                    }
                                    catch (Exception ex)
                                    {
                                        _log.Write(ex);
                                    }
                                }
                            }

                            //extract scope files from backup
                            foreach (ZipArchiveEntry entry in backupZip.Entries)
                            {
                                if (entry.FullName.StartsWith("scopes/", StringComparison.Ordinal))
                                {
                                    try
                                    {
                                        await entry.ExtractToFileAsync(Path.Combine(_configFolder, "scopes", entry.Name), true);
                                    }
                                    catch (Exception ex)
                                    {
                                        _log.Write(ex);
                                    }
                                }
                            }
                        }
                        finally
                        {
                            //start dhcp server
                            _dhcpServer.Start();
                        }
                    }

                    if (stats)
                    {
                        if (deleteExistingFiles)
                        {
                            //delete existing stats files
                            string[] hourlyStatsFiles = Directory.GetFiles(Path.Combine(_configFolder, "stats"), "*.stat", SearchOption.TopDirectoryOnly);

                            foreach (string hourlyStatsFile in hourlyStatsFiles)
                            {
                                try
                                {
                                    File.Delete(hourlyStatsFile);
                                }
                                catch (Exception ex)
                                {
                                    _log.Write(ex);
                                }
                            }

                            string[] dailyStatsFiles = Directory.GetFiles(Path.Combine(_configFolder, "stats"), "*.dstat", SearchOption.TopDirectoryOnly);

                            foreach (string dailyStatsFile in dailyStatsFiles)
                            {
                                try
                                {
                                    File.Delete(dailyStatsFile);
                                }
                                catch (Exception ex)
                                {
                                    _log.Write(ex);
                                }
                            }
                        }

                        //extract stats files from backup
                        foreach (ZipArchiveEntry entry in backupZip.Entries)
                        {
                            if (entry.FullName.StartsWith("stats/", StringComparison.Ordinal))
                            {
                                try
                                {
                                    await entry.ExtractToFileAsync(Path.Combine(_configFolder, "stats", entry.Name), true);
                                }
                                catch (Exception ex)
                                {
                                    _log.Write(ex);
                                }
                            }
                        }

                        //reload stats
                        _dnsServer.StatsManager.ReloadStats();
                    }
                }
            }

            return signInChanged;
        }

        /// <summary>
        /// Adds a stored certificate under the path its setting names, when that path is inside the config folder, as
        /// upstream's backup added the file.
        /// </summary>
        private async Task CreateCertificateBackupEntryAsync(ZipArchive backupZip, string certificatePath, StoredCertificate certificate)
        {
            if (string.IsNullOrEmpty(certificatePath) || (certificate is null))
                return;

            string absolutePath = _log.ConvertToAbsolutePath(certificatePath);
            if (!absolutePath.StartsWith(_configFolder.TrimEnd(['/', '\\']) + Path.DirectorySeparatorChar, Environment.OSVersion.Platform == PlatformID.Win32NT ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                return;

            string entryName = _log.ConvertToRelativePath(absolutePath).Replace('\\', '/');
            await using (Stream stream = backupZip.CreateEntry(entryName).Open())
            {
                await stream.WriteAsync(certificate.Pkcs12);
            }
        }

        private static async Task CreateBackupEntryFromSharedFileAsync(ZipArchive backupZip, string sourceFileName, string entryName)
        {
            await using (FileStream fS = new FileStream(sourceFileName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                ZipArchiveEntry entry = backupZip.CreateEntry(entryName);

                DateTime lastWrite = File.GetLastWriteTime(sourceFileName);

                // If file to be archived has an invalid last modified time, use the first datetime representable in the Zip timestamp format
                // (midnight on January 1, 1980):
                if (lastWrite.Year < 1980 || lastWrite.Year > 2107)
                    lastWrite = new DateTime(1980, 1, 1, 0, 0, 0);

                entry.LastWriteTime = lastWrite;

                await using (Stream sE = entry.Open())
                {
                    await fS.CopyToAsync(sE);
                }
            }
        }

        #endregion

        #region private

        private void RestartService(bool restartDnsService, bool restartWebService)
        {
            RestartService(restartDnsService, restartWebService, _webServiceLocalAddresses, _webServiceHttpPort, _webServiceTlsPort);
        }

        /// <summary>The most recent restart of the web service or DNS service, which tests wait on.</summary>
        internal Task LastRestart { get; private set; } = Task.CompletedTask;

        private void RestartService(bool restartDnsService, bool restartWebService, IReadOnlyList<IPAddress> oldWebServiceLocalAddresses, int oldWebServiceHttpPort, int oldWebServiceTlsPort)
        {
            LastRestart = Task.Run(async delegate ()
            {
                if (restartWebService)
                {
                    try
                    {
                        await Task.Delay(2000); //wait for this HTTP response to be delivered before stopping web server

                        _log.Write("Attempting to restart web service.");

                        try
                        {
                            await RestartWebServiceAsync(
                                oldWebServiceLocalAddresses,
                                oldWebServiceHttpPort,
                                oldWebServiceTlsPort
                            );

                            _log.Write("Web service was restarted successfully.");
                        }
                        catch (Exception ex)
                        {
                            _log.Write("Failed to restart web service.", ex);
                        }
                    }
                    catch (Exception ex)
                    {
                        _log.Write(ex);
                    }
                }

                if (restartDnsService)
                {
                    try
                    {
                        _log.Write("Attempting to restart DNS service.");

                        await _dnsServer.StopAsync();
                        await _dnsServer.StartAsync();

                        _log.Write("DNS service was restarted successfully.");
                    }
                    catch (Exception ex)
                    {
                        _log.Write("Failed to restart DNS service.", ex);
                    }
                }
            });
        }

        #endregion

        #region server version

        private string GetServerVersion()
        {
            return GetCleanVersion(_currentVersion);
        }

        internal static string GetCleanVersion(Version version)
        {
            string strVersion = version.Major + "." + version.Minor;

            if (version.Build > 0)
                strVersion += "." + version.Build;

            if (version.Revision > 0)
                strVersion += "." + version.Revision;

            return strVersion;
        }

        #endregion

        #region web service

        private async Task TryStartWebServiceAsync(IReadOnlyList<IPAddress> oldWebServiceLocalAddresses, int oldWebServiceHttpPort, int oldWebServiceTlsPort)
        {
            try
            {
                _webServiceLocalAddresses = WebUtilities.GetValidKestrelLocalAddresses(_webServiceLocalAddresses);

                await StartWebServiceAsync(false);
                return;
            }
            catch (Exception ex)
            {
                _log.Write("Web Service failed to start.", ex);
            }

            _log.Write("Attempting to revert Web Service end point changes ...");

            try
            {
                _webServiceLocalAddresses = WebUtilities.GetValidKestrelLocalAddresses(oldWebServiceLocalAddresses);
                _webServiceHttpPort = oldWebServiceHttpPort;
                _webServiceTlsPort = oldWebServiceTlsPort;

                await StartWebServiceAsync(false);

                SaveSettingsSoon(); //save reverted changes

                return;
            }
            catch (Exception ex2)
            {
                _log.Write("Web Service failed to start.", ex2);
            }

            _log.Write("Attempting to start Web Service on ANY (0.0.0.0) fallback address...");

            try
            {
                _webServiceLocalAddresses = [IPAddress.Any];

                await StartWebServiceAsync(true);
                return;
            }
            catch (Exception ex3)
            {
                _log.Write("Web Service failed to start.", ex3);
            }

            _log.Write("Attempting to start Web Service on loopback (127.0.0.1) fallback address...");

            _webServiceLocalAddresses = [IPAddress.Loopback];

            await StartWebServiceAsync(true);
        }

        private async Task StartWebServiceAsync(bool httpOnlyMode)
        {
            try
            {
                _webService = await StartWebApplicationAsync(httpOnlyMode, null);
            }
            catch
            {
                await StopWebServiceAsync();
                throw;
            }
        }

        /// <summary>
        /// Builds and starts the web service. With <paramref name="formerEndPoints"/> set, it is the console kept at
        /// the addresses it just left: it listens only there, without Unix sockets or single sign-on.
        /// </summary>
        private async Task<WebApplication> StartWebApplicationAsync(
            bool httpOnlyMode,
            IReadOnlyList<WebServiceEndPoint> formerEndPoints
        )
        {
            WebApplicationBuilder builder = WebApplication.CreateBuilder();

            bool ssoEnabled = (formerEndPoints is null) && _authManager.SsoEnabled
                && (_authManager.SsoAuthority is not null) && (_authManager.SsoClientId is not null)
                && (_authManager.SsoClientSecret is not null);
            if (ssoEnabled)
            {
                builder.Services.AddAuthentication(delegate (AuthenticationOptions options)
                {
                    options.DefaultScheme = BearerTokenDefaults.AuthenticationScheme;
                    options.DefaultChallengeScheme = OpenIdConnectDefaults.AuthenticationScheme;
                })
                .AddBearerToken()
                .AddOpenIdConnect(delegate (OpenIdConnectOptions options)
                {
                    options.Authority = _authManager.SsoAuthority.AbsoluteUri;
                    options.ClientId = _authManager.SsoClientId;
                    options.ClientSecret = _authManager.SsoClientSecret;
                    options.RequireHttpsMetadata = false;
                    options.ResponseType = OpenIdConnectResponseType.Code;
                    options.ResponseMode = OpenIdConnectResponseMode.FormPost;

                    _ssoHttpHandler?.Dispose();
                    _ssoHttpClient?.Dispose();

                    _ssoHttpHandler = new HttpClientNetworkHandler
                    {
                        Proxy = _dnsServer.Proxy,
                        NetworkType = HttpClientNetworkHandler.GetNetworkType(_dnsServer.IPv6Mode),
                        DnsClient = _dnsServer
                    };

                    _ssoHttpClient = new HttpClient(_ssoHttpHandler);

                    options.BackchannelHttpHandler = _ssoHttpHandler;
                    options.Backchannel = _ssoHttpClient;

                    options.Scope.Clear();

                    foreach (string scope in _authManager.SsoScopes)
                        options.Scope.Add(scope);

                    //setup user info endpoint json key map for supported claim types
                    options.ClaimActions.MapUniqueJsonKey("sub", "sub");
                    options.ClaimActions.MapUniqueJsonKey("email", "email");
                    options.ClaimActions.MapUniqueJsonKey("preferred_username", "preferred_username");
                    options.ClaimActions.MapUniqueJsonKey("upn", "upn");
                    options.ClaimActions.MapUniqueJsonKey("nickname", "nickname");
                    options.ClaimActions.MapUniqueJsonKey("name", "name");
                    options.ClaimActions.MapUniqueJsonKey("given_name", "given_name");
                    options.ClaimActions.MapJsonKey("groups", "groups");
                    options.ClaimActions.MapJsonKey("roles", "roles");

                    options.CallbackPath = new PathString("/sso/callback");

                    if (_authManager.SsoMetadataAddress is not null)
                        options.ConfigurationManager = new ConfigurationManager<OpenIdConnectConfiguration>(_authManager.SsoMetadataAddress.AbsoluteUri, new OpenIdConnectConfigurationRetriever(), new HttpDocumentRetriever(_ssoHttpClient) { RequireHttps = false });

                    options.Events = new OpenIdConnectEvents
                    {
                        OnRedirectToIdentityProvider = async delegate (RedirectContext context)
                        {
                            OpenIdConnectConfiguration configuration = await context.Options.ConfigurationManager.GetConfigurationAsync(context.HttpContext.RequestAborted);

                            context.Options.GetClaimsFromUserInfoEndpoint = !string.IsNullOrEmpty(configuration.UserInfoEndpoint);
                        },
                        OnMessageReceived = delegate (Microsoft.AspNetCore.Authentication.OpenIdConnect.MessageReceivedContext context)
                        {
                            ConsoleSso.RememberReturnPath(context.HttpContext, context.Properties);

                            return Task.CompletedTask;
                        },
                        OnTicketReceived = async delegate (TicketReceivedContext context)
                        {
                            context.HandleResponse();

                            string consoleReturnPath = ConsoleSso.ReturnPathOf(context.Properties);

                            if ((context.Principal is null) || (context.Principal.Identity is null) || !context.Principal.Identity.IsAuthenticated)
                                context.Response.Redirect(ConsoleSso.ErrorLocation(consoleReturnPath, "SSO authentication failed. Please try again."));
                            else
                                await _authApi.SsoLoginFinalizeAsync(context.HttpContext, context.Principal, consoleReturnPath);
                        },
                        OnAuthenticationFailed = delegate (AuthenticationFailedContext context)
                        {
                            _log.Write(GetRemoteEndPoint(context.HttpContext), context.Exception);

                            context.HandleResponse();
                            context.Response.Redirect(ConsoleSso.ErrorLocation(ConsoleSso.RememberedReturnPath(context.HttpContext), "SSO authentication failed. Please try again."));

                            return Task.CompletedTask;
                        },
                        OnRemoteFailure = delegate (RemoteFailureContext context)
                        {
                            if (context.Failure is not null)
                                _log.Write(GetRemoteEndPoint(context.HttpContext), context.Failure);

                            context.HandleResponse();
                            context.Response.Redirect(ConsoleSso.ErrorLocation(ConsoleSso.ReturnPathOf(context.Properties) ?? ConsoleSso.RememberedReturnPath(context.HttpContext), "SSO remote failure. Please contact your administrator."));

                            return Task.CompletedTask;
                        }
                    };
                });

                builder.Services.AddAuthorization();
            }

            builder.Environment.ContentRootFileProvider = new PhysicalFileProvider(_appFolder)
            {
                UseActivePolling = true,
                UsePollingFileWatcher = true
            };

            string wwwFolderPath = Environment.GetEnvironmentVariable("DNS_SERVER_WEB_SERVICE_WWW_FOLDER_PATH");
            if (string.IsNullOrEmpty(wwwFolderPath))
            {
                wwwFolderPath = Path.Combine(_appFolder, "www");
            }
            else if (!Directory.Exists(wwwFolderPath))
            {
                _log.Write("Web Service is falling back to the default web root folder since the folder configured by the DNS_SERVER_WEB_SERVICE_WWW_FOLDER_PATH environment variable does not exist: " + wwwFolderPath);
                wwwFolderPath = Path.Combine(_appFolder, "www");
            }

            builder.Environment.WebRootFileProvider = new PhysicalFileProvider(wwwFolderPath)
            {
                UseActivePolling = true,
                UsePollingFileWatcher = true
            };

            builder.Services.AddResponseCompression(delegate (ResponseCompressionOptions options)
            {
                options.EnableForHttps = true;
            });

            builder.WebHost.ConfigureKestrel(delegate (WebHostBuilderContext context, KestrelServerOptions serverOptions)
            {
                serverOptions.AddServerHeader = false;
                serverOptions.Limits.MaxRequestBodySize = int.MaxValue;

                if (formerEndPoints is not null)
                {
                    foreach (WebServiceEndPoint endPoint in formerEndPoints)
                    {
                        if (endPoint.Tls)
                            serverOptions.Listen(endPoint.Address, endPoint.Port, ConfigureHttpsListener);
                        else
                            serverOptions.Listen(endPoint.Address, endPoint.Port);
                    }

                    return;
                }

                //http
                foreach (IPAddress webServiceLocalAddress in _webServiceLocalAddresses)
                    serverOptions.Listen(webServiceLocalAddress, _webServiceHttpPort);

                //http unix socket
                if (!httpOnlyMode && _webServiceEnableHttpUnixSocket && (_webServiceHttpUnixSocket is not null))
                {
                    try
                    {
                        if (File.Exists(_webServiceHttpUnixSocket))
                            File.Delete(_webServiceHttpUnixSocket);
                    }
                    catch (Exception ex)
                    {
                        _log.Write(ex);
                    }

                    serverOptions.ListenUnixSocket(_webServiceHttpUnixSocket);
                }

                //https unix socket
                if (!httpOnlyMode && _webServiceEnableTlsUnixSocket && (_webServiceTlsUnixSocket is not null) && (_webServiceSslServerAuthenticationOptions is not null))
                {
                    try
                    {
                        if (File.Exists(_webServiceTlsUnixSocket))
                            File.Delete(_webServiceTlsUnixSocket);
                    }
                    catch (Exception ex)
                    {
                        _log.Write(ex);
                    }

                    serverOptions.ListenUnixSocket(_webServiceTlsUnixSocket, delegate (ListenOptions listenOptions)
                    {
                        if (IsHttp2Supported())
                            listenOptions.Protocols = HttpProtocols.Http1AndHttp2;
                        else
                            listenOptions.Protocols = HttpProtocols.Http1;

                        listenOptions.UseHttps(delegate (SslStream stream, SslClientHelloInfo clientHelloInfo, object state, CancellationToken cancellationToken)
                        {
                            return ValueTask.FromResult(_webServiceSslServerAuthenticationOptions);
                        }, null);
                    });
                }

                //https
                if (!httpOnlyMode && _webServiceEnableTls && (_webServiceSslServerAuthenticationOptions is not null))
                {
                    foreach (IPAddress webServiceLocalAddress in _webServiceLocalAddresses)
                        serverOptions.Listen(webServiceLocalAddress, _webServiceTlsPort, ConfigureHttpsListener);
                }
            });

            builder.Services.Configure(delegate (FormOptions options)
            {
                options.MultipartBodyLengthLimit = int.MaxValue;
            });

            builder.Logging.ClearProviders();

            WebApplication app = builder.Build();

            if (ssoEnabled)
            {
                app.Use(delegate (HttpContext context, Func<Task> next)
                {
                    //to allow OIDC to generate correct redirect URI for the callback
                    IPAddress remoteIP = context.Connection.RemoteIpAddress;
                    if ((remoteIP is not null) && NetworkAccessControl.IsAddressAllowed(remoteIP, _webServiceReverseProxyAddresses))
                    {
                        string strScheme = context.Request.Headers["X-Forwarded-Proto"];
                        if (!string.IsNullOrEmpty(strScheme))
                            context.Request.Scheme = strScheme;

                        string strHost = context.Request.Headers["X-Forwarded-Host"];
                        if (!string.IsNullOrEmpty(strHost))
                            context.Request.Host = new HostString(strHost);

                        string strPathBase = context.Request.Headers["X-Forwarded-Prefix"];
                        if (!string.IsNullOrEmpty(strPathBase))
                            context.Request.PathBase = new PathString(strPathBase);
                    }

                    return next();
                });

                app.UseAuthentication();
                app.UseAuthorization();
            }

            app.UseResponseCompression();

            if (!httpOnlyMode && _webServiceHttpToTlsRedirect && _webServiceEnableTls && (_webServiceSslServerAuthenticationOptions is not null))
                app.Use(WebServiceHttpsRedirectionMiddleware);

            ConsoleFiles.Map(app, _appFolder, () => _webServiceCspFrameAncestorsHeader);

            app.UseDefaultFiles();
            app.UseStaticFiles(new StaticFileOptions()
            {
                OnPrepareResponse = delegate (StaticFileResponseContext ctx)
                {
                    ctx.Context.Response.Headers["X-Robots-Tag"] = "noindex, nofollow";
                    ctx.Context.Response.Headers.CacheControl = "no-cache";
                    ctx.Context.Response.Headers.XContentTypeOptions = "nosniff";
                    ctx.Context.Response.Headers["Referrer-Policy"] = "same-origin";
                    ctx.Context.Response.Headers.ContentSecurityPolicy =
                        "default-src 'self'; " +
                        "script-src 'self' 'unsafe-inline' 'unsafe-eval'; " +
                        "style-src 'self' 'unsafe-inline'; " +
                        "img-src 'self' data:; " +
                        $"frame-ancestors {_webServiceCspFrameAncestorsHeader};";

                    if (_webServiceCspFrameAncestorsHeader.Equals("'none'", StringComparison.OrdinalIgnoreCase))
                        ctx.Context.Response.Headers.XFrameOptions = "DENY";
                },
                ServeUnknownFileTypes = true
            });

            ConfigureWebServiceRoutes(app);

            if (formerEndPoints is not null)
            {
                try
                {
                    await app.StartAsync();
                }
                catch
                {
                    await app.DisposeAsync();
                    throw;
                }

                foreach (WebServiceEndPoint endPoint in formerEndPoints)
                {
                    _log.Write(
                        new IPEndPoint(endPoint.Address, endPoint.Port),
                        endPoint.Tls ? "Https" : "Http",
                        "Web Service keeps answering at its former address for " + FormerAddressWindow + "."
                    );
                }

                return app;
            }

            try
            {
                await app.StartAsync();

                foreach (IPAddress webServiceLocalAddress in _webServiceLocalAddresses)
                {
                    _log.Write(new IPEndPoint(webServiceLocalAddress, _webServiceHttpPort), "Http", "Web Service was bound successfully.");

                    if (!httpOnlyMode && _webServiceEnableTls && (_webServiceSslServerAuthenticationOptions is not null))
                        _log.Write(new IPEndPoint(webServiceLocalAddress, _webServiceTlsPort), "Https", "Web Service was bound successfully.");
                }

                if (!httpOnlyMode && _webServiceEnableHttpUnixSocket && (_webServiceHttpUnixSocket is not null))
                    _log.Write(new UnixDomainSocketEndPoint(_webServiceHttpUnixSocket), "HttpUnix", "Web Service was bound successfully.");

                if (!httpOnlyMode && _webServiceEnableTlsUnixSocket && (_webServiceTlsUnixSocket is not null) && (_webServiceSslServerAuthenticationOptions is not null))
                    _log.Write(new UnixDomainSocketEndPoint(_webServiceTlsUnixSocket), "HttpsUnix", "Web Service was bound successfully.");
            }
            catch
            {
                await app.DisposeAsync();

                foreach (IPAddress webServiceLocalAddress in _webServiceLocalAddresses)
                {
                    _log.Write(new IPEndPoint(webServiceLocalAddress, _webServiceHttpPort), "Http", "Web Service failed to bind.");

                    if (!httpOnlyMode && _webServiceEnableTls && (_webServiceSslServerAuthenticationOptions is not null))
                        _log.Write(new IPEndPoint(webServiceLocalAddress, _webServiceTlsPort), "Https", "Web Service failed to bind.");
                }

                if (!httpOnlyMode && _webServiceEnableHttpUnixSocket && (_webServiceHttpUnixSocket is not null))
                    _log.Write(new UnixDomainSocketEndPoint(_webServiceHttpUnixSocket), "HttpUnix", "Web Service failed to bind.");

                if (!httpOnlyMode && _webServiceEnableTlsUnixSocket && (_webServiceTlsUnixSocket is not null) && (_webServiceSslServerAuthenticationOptions is not null))
                    _log.Write(new UnixDomainSocketEndPoint(_webServiceTlsUnixSocket), "HttpsUnix", "Web Service failed to bind.");

                throw;
            }

            _ssoEnabled = ssoEnabled;
            return app;
        }

        private void ConfigureHttpsListener(ListenOptions listenOptions)
        {
            if (_webServiceEnableHttp3)
                listenOptions.Protocols = HttpProtocols.Http1AndHttp2AndHttp3;
            else if (IsHttp2Supported())
                listenOptions.Protocols = HttpProtocols.Http1AndHttp2;
            else
                listenOptions.Protocols = HttpProtocols.Http1;

            listenOptions.UseHttps(
                (stream, clientHelloInfo, state, cancellationToken) =>
                    ValueTask.FromResult(_webServiceSslServerAuthenticationOptions),
                null
            );
        }

        private async Task StopWebServiceAsync()
        {
            await CloseFormerWebServiceAsync();

            if (_webService is not null)
            {
                await _webService.DisposeAsync();
                _webService = null;
            }

            _ssoHttpHandler?.Dispose();
            _ssoHttpClient?.Dispose();
        }

        private bool IsHttp2Supported()
        {
            if (_webServiceEnableHttp3)
                return true;

            switch (Environment.OSVersion.Platform)
            {
                case PlatformID.Win32NT:
                    return Environment.OSVersion.Version.Major >= 10; //http/2 supported on Windows Server 2016/Windows 10 or later

                case PlatformID.Unix:
                    return true; //http/2 supported on Linux with OpenSSL 1.0.2 or later (for example, Ubuntu 16.04 or later)

                default:
                    return false;
            }
        }

        private IPEndPoint GetRemoteEndPoint(HttpContext context)
        {
            try
            {
                IPAddress remoteIP = context.Connection.RemoteIpAddress; //will be null for unix socket
                if ((remoteIP is not null) && remoteIP.IsIPv4MappedToIPv6)
                    remoteIP = remoteIP.MapToIPv4();

                if (!string.IsNullOrEmpty(_webServiceRealIpHeader) && ((remoteIP is null) || NetworkAccessControl.IsAddressAllowed(remoteIP, _webServiceReverseProxyAddresses)))
                {
                    //get the real IP address of the requesting client from X-Real-IP header set in nginx proxy_pass block
                    string xRealIp = context.Request.Headers[_webServiceRealIpHeader];
                    if (IPAddress.TryParse(xRealIp, out IPAddress address))
                        return new IPEndPoint(address, 0);
                }

                if (remoteIP is not null)
                    return new IPEndPoint(remoteIP, context.Connection.RemotePort);
            }
            catch
            { }

            return IPENDPOINT_ANY_0;
        }

        private void ConfigureWebServiceRoutes(WebApplication app)
        {
            app.UseExceptionHandler(WebServiceExceptionHandler);

            app.Use(WebServiceApiMiddleware);

            app.UseRouting();

            //new api
            RouteGroupBuilder apiV1 = ApiV1.Map(app, this);
            ConfigureApiV1?.Invoke(apiV1);

            //status
            app.MapGetAndPost("/api/status", _authApi.StatusAsync);

            //sso
            app.MapGetAndPost("/sso/login", _authApi.SsoLoginAsync);
            app.MapGetAndPost("/api/sso/status", _authApi.StatusAsync); //depricated

            //user auth
            app.MapGetAndPost("/api/user/login", delegate (HttpContext context) { return _authApi.LoginAsync(context, UserSessionType.Standard); });
            app.MapGetAndPost("/api/user/createToken", _authApi.CreateTokenAsync);
            app.MapGetAndPost("/api/user/logout", _authApi.LogoutAsync);

            //user
            app.MapGetAndPost("/api/user/createSingleUseToken", _authApi.CreateSingleUseToken);
            app.MapGetAndPost("/api/user/session/get", _authApi.GetCurrentSessionDetails);
            app.MapGetAndPost("/api/user/session/delete", delegate (HttpContext context) { return _authApi.DeleteSessionAsync(context, false); });
            app.MapGetAndPost("/api/user/changePassword", _authApi.ChangePasswordAsync);
            app.MapGetAndPost("/api/user/2fa/init", _authApi.Initialize2FAAsync);
            app.MapGetAndPost("/api/user/2fa/enable", _authApi.Enable2FAAsync);
            app.MapGetAndPost("/api/user/2fa/disable", _authApi.Disable2FAAsync);
            app.MapGetAndPost("/api/user/profile/get", _authApi.GetProfile);
            app.MapGetAndPost("/api/user/profile/set", _authApi.SetProfileAsync);

            //dashboard
            app.MapGetAndPost("/api/dashboard/metrics/json", _dashboardApi.GetMetricsJson);
            app.MapGetAndPost("/api/dashboard/metrics/text", _dashboardApi.GetMetricsText);
            app.MapGetAndPost("/api/dashboard/stats/get", _dashboardApi.GetStatsAsync);
            app.MapGetAndPost("/api/dashboard/stats/getTop", _dashboardApi.GetTopStatsAsync);
            app.MapGetAndPost("/api/dashboard/stats/deleteAll", _logsApi.DeleteAllStats);

            //zones
            app.MapGetAndPost("/api/zones/list", _zonesApi.ListZones);
            app.MapGetAndPost("/api/zones/create", _zonesApi.CreateZoneAsync);
            app.MapGetAndPost("/api/zones/import", _zonesApi.ImportZoneAsync);
            app.MapGetAndPost("/api/zones/export", _zonesApi.ExportZoneAsync);
            app.MapGetAndPost("/api/zones/clone", _zonesApi.CloneZoneAsync);
            app.MapGetAndPost("/api/zones/convert", _zonesApi.ConvertZone);
            app.MapGetAndPost("/api/zones/enable", _zonesApi.EnableZone);
            app.MapGetAndPost("/api/zones/disable", _zonesApi.DisableZone);
            app.MapGetAndPost("/api/zones/delete", _zonesApi.DeleteZoneAsync);
            app.MapGetAndPost("/api/zones/resync", _zonesApi.ResyncZone);
            app.MapGetAndPost("/api/zones/options/get", _zonesApi.GetZoneOptions);
            app.MapGetAndPost("/api/zones/options/set", _zonesApi.SetZoneOptions);
            app.MapGetAndPost("/api/zones/permissions/get", delegate (HttpContext context) { _authApi.GetPermissionDetails(context, PermissionSection.Zones); });
            app.MapGetAndPost("/api/zones/permissions/set", delegate (HttpContext context) { return _authApi.SetPermissionsDetailsAsync(context, PermissionSection.Zones); });
            app.MapGetAndPost("/api/zones/dnssec/sign", _zonesApi.SignPrimaryZone);
            app.MapGetAndPost("/api/zones/dnssec/unsign", _zonesApi.UnsignPrimaryZone);
            app.MapGetAndPost("/api/zones/dnssec/viewDS", _zonesApi.GetPrimaryZoneDsInfo);
            app.MapGetAndPost("/api/zones/dnssec/properties/get", _zonesApi.GetPrimaryZoneDnssecProperties);
            app.MapGetAndPost("/api/zones/dnssec/properties/convertToNSEC", _zonesApi.ConvertPrimaryZoneToNSEC);
            app.MapGetAndPost("/api/zones/dnssec/properties/convertToNSEC3", _zonesApi.ConvertPrimaryZoneToNSEC3);
            app.MapGetAndPost("/api/zones/dnssec/properties/updateNSEC3Params", _zonesApi.UpdatePrimaryZoneNSEC3Parameters);
            app.MapGetAndPost("/api/zones/dnssec/properties/updateDnsKeyTtl", _zonesApi.UpdatePrimaryZoneDnssecDnsKeyTtl);
            app.MapGetAndPost("/api/zones/dnssec/properties/generatePrivateKey", _zonesApi.AddPrimaryZoneDnssecPrivateKey);
            app.MapGetAndPost("/api/zones/dnssec/properties/addPrivateKey", _zonesApi.AddPrimaryZoneDnssecPrivateKey);
            app.MapGetAndPost("/api/zones/dnssec/properties/updatePrivateKey", _zonesApi.UpdatePrimaryZoneDnssecPrivateKey);
            app.MapGetAndPost("/api/zones/dnssec/properties/deletePrivateKey", _zonesApi.DeletePrimaryZoneDnssecPrivateKey);
            app.MapGetAndPost("/api/zones/dnssec/properties/publishAllPrivateKeys", _zonesApi.PublishAllGeneratedPrimaryZoneDnssecPrivateKeys);
            app.MapGetAndPost("/api/zones/dnssec/properties/activateKskDnsKey", _zonesApi.ActivatePrimaryZoneKskDnsKey);
            app.MapGetAndPost("/api/zones/dnssec/properties/rolloverDnsKey", _zonesApi.RolloverPrimaryZoneDnsKey);
            app.MapGetAndPost("/api/zones/dnssec/properties/retireDnsKey", _zonesApi.RetirePrimaryZoneDnsKeyAsync);
            app.MapGetAndPost("/api/zones/records/add", _zonesApi.AddRecordAsync);
            app.MapGetAndPost("/api/zones/records/get", _zonesApi.GetRecords);
            app.MapGetAndPost("/api/zones/records/update", _zonesApi.UpdateRecordAsync);
            app.MapGetAndPost("/api/zones/records/delete", _zonesApi.DeleteRecord);

            //cache
            app.MapGetAndPost("/api/cache/list", _otherZonesApi.ListCachedZones);
            app.MapGetAndPost("/api/cache/delete", _otherZonesApi.DeleteCachedZone);
            app.MapGetAndPost("/api/cache/flush", _otherZonesApi.FlushCache);

            //allowed
            app.MapGetAndPost("/api/allowed/list", _otherZonesApi.ListAllowedZones);
            app.MapGetAndPost("/api/allowed/add", _otherZonesApi.AllowZone);
            app.MapGetAndPost("/api/allowed/delete", _otherZonesApi.DeleteAllowedZone);
            app.MapGetAndPost("/api/allowed/flush", _otherZonesApi.FlushAllowedZone);
            app.MapGetAndPost("/api/allowed/import", _otherZonesApi.ImportAllowedZones);
            app.MapGetAndPost("/api/allowed/export", _otherZonesApi.ExportAllowedZonesAsync);

            //blocked
            app.MapGetAndPost("/api/blocked/list", _otherZonesApi.ListBlockedZones);
            app.MapGetAndPost("/api/blocked/add", _otherZonesApi.BlockZone);
            app.MapGetAndPost("/api/blocked/delete", _otherZonesApi.DeleteBlockedZone);
            app.MapGetAndPost("/api/blocked/flush", _otherZonesApi.FlushBlockedZone);
            app.MapGetAndPost("/api/blocked/import", _otherZonesApi.ImportBlockedZones);
            app.MapGetAndPost("/api/blocked/export", _otherZonesApi.ExportBlockedZonesAsync);

            //apps
            app.MapGetAndPost("/api/apps/list", _appsApi.ListInstalledApps);
            app.MapPost("/api/apps/install", _appsApi.InstallAppAsync);
            app.MapPost("/api/apps/update", _appsApi.UpdateAppAsync);
            app.MapGetAndPost("/api/apps/uninstall", _appsApi.UninstallAppAsync);
            app.MapGetAndPost("/api/apps/config/get", _appsApi.GetAppConfigAsync);
            app.MapGetAndPost("/api/apps/config/set", _appsApi.SetAppConfigAsync);

            //dns client
            app.MapGetAndPost("/api/dnsClient/resolve", _api.ResolveQueryAsync);
            app.MapGetAndPost("/api/dnsClient/healthCheck", _api.HealthCheckAsync);

            //settings
            app.MapGetAndPost("/api/settings/get", _settingsApi.GetDnsSettings);
            app.MapGetAndPost("/api/settings/set", _settingsApi.SetDnsSettingsAsync);
            app.MapGetAndPost("/api/settings/getTsigKeyNames", _settingsApi.GetTsigKeyNames);
            app.MapGetAndPost("/api/settings/forceUpdateBlockLists", _settingsApi.ForceUpdateBlockLists);
            app.MapGetAndPost("/api/settings/temporaryDisableBlocking", _settingsApi.TemporaryDisableBlocking);
            app.MapGetAndPost("/api/settings/backup", _settingsApi.BackupSettingsAsync);
            app.MapPost("/api/settings/restore", _settingsApi.RestoreSettingsAsync);

            //dhcp
            app.MapGetAndPost("/api/dhcp/leases/list", _dhcpApi.ListDhcpLeases);
            app.MapGetAndPost("/api/dhcp/leases/remove", _dhcpApi.RemoveDhcpLease);
            app.MapGetAndPost("/api/dhcp/leases/convertToReserved", _dhcpApi.ConvertToReservedLease);
            app.MapGetAndPost("/api/dhcp/leases/convertToDynamic", _dhcpApi.ConvertToDynamicLease);
            app.MapGetAndPost("/api/dhcp/scopes/list", _dhcpApi.ListDhcpScopes);
            app.MapGetAndPost("/api/dhcp/scopes/get", _dhcpApi.GetDhcpScope);
            app.MapGetAndPost("/api/dhcp/scopes/set", _dhcpApi.SetDhcpScopeAsync);
            app.MapGetAndPost("/api/dhcp/scopes/addReservedLease", _dhcpApi.AddReservedLease);
            app.MapGetAndPost("/api/dhcp/scopes/removeReservedLease", _dhcpApi.RemoveReservedLease);
            app.MapGetAndPost("/api/dhcp/scopes/enable", _dhcpApi.EnableDhcpScopeAsync);
            app.MapGetAndPost("/api/dhcp/scopes/disable", _dhcpApi.DisableDhcpScope);
            app.MapGetAndPost("/api/dhcp/scopes/delete", _dhcpApi.DeleteDhcpScope);

            //administration
            app.MapGetAndPost("/api/admin/sessions/list", _authApi.ListSessions);
            app.MapGetAndPost("/api/admin/sessions/createToken", _authApi.CreateApiTokenAsync);
            app.MapGetAndPost("/api/admin/sessions/delete", delegate (HttpContext context) { return _authApi.DeleteSessionAsync(context, true); });
            app.MapGetAndPost("/api/admin/users/list", _authApi.ListUsers);
            app.MapGetAndPost("/api/admin/users/create", _authApi.CreateUserAsync);
            app.MapGetAndPost("/api/admin/users/get", _authApi.GetUserDetails);
            app.MapGetAndPost("/api/admin/users/set", _authApi.SetUserDetailsAsync);
            app.MapGetAndPost("/api/admin/users/delete", _authApi.DeleteUserAsync);
            app.MapGetAndPost("/api/admin/groups/list", _authApi.ListGroups);
            app.MapGetAndPost("/api/admin/groups/create", _authApi.CreateGroupAsync);
            app.MapGetAndPost("/api/admin/groups/get", _authApi.GetGroupDetails);
            app.MapGetAndPost("/api/admin/groups/set", _authApi.SetGroupDetailsAsync);
            app.MapGetAndPost("/api/admin/groups/delete", _authApi.DeleteGroupAsync);
            app.MapGetAndPost("/api/admin/permissions/list", _authApi.ListPermissions);
            app.MapGetAndPost("/api/admin/permissions/get", delegate (HttpContext context) { _authApi.GetPermissionDetails(context, PermissionSection.Unknown); });
            app.MapGetAndPost("/api/admin/permissions/set", delegate (HttpContext context) { return _authApi.SetPermissionsDetailsAsync(context, PermissionSection.Unknown); });
            app.MapGetAndPost("/api/admin/sso/get", _authApi.GetSsoConfig);
            app.MapGetAndPost("/api/admin/sso/set", _authApi.SetSsoConfigAsync);

            //logs
            app.MapGetAndPost("/api/logs/list", _logsApi.ListLogs);
            app.MapGetAndPost("/api/logs/download", _logsApi.DownloadLogAsync);
            app.MapGetAndPost("/api/logs/delete", _logsApi.DeleteLog);
            app.MapGetAndPost("/api/logs/deleteAll", _logsApi.DeleteAllLogs);
            app.MapGetAndPost("/api/logs/query", _logsApi.QueryLogsAsync);
            app.MapGetAndPost("/api/logs/export", _logsApi.ExportLogsAsync);

            //fallback
            app.MapFallback("/api/{*path}", delegate (HttpContext context)
            {
                //mark api fallback
                context.Items["apiFallback"] = string.Empty;
            });
        }

        private Task WebServiceHttpsRedirectionMiddleware(HttpContext context, RequestDelegate next)
        {
            if (context.Request.IsHttps || (context.Connection.RemoteIpAddress is null)) //no redirect for unix socket connection too
                return next(context);

            context.Response.Redirect("https://" + (context.Request.Host.HasValue ? context.Request.Host.Host : _dnsServer.ServerDomain) + (_webServiceTlsPort == 443 ? "" : ":" + _webServiceTlsPort) + context.Request.Path + (context.Request.QueryString.HasValue ? context.Request.QueryString.Value : ""), false, true);
            return Task.CompletedTask;
        }

        private async Task WebServiceApiMiddleware(HttpContext context, RequestDelegate next)
        {
            HttpRequest request = context.Request;

            //the new api does its own auth, errors, and json
            if (ApiV1.IsApiV1Path(request.Path))
            {
                await next(context);
                return;
            }

            bool needsJsonResponseObject;

            switch (request.Path)
            {
                case "/api/status":
                case "/api/sso/status":
                case "/api/user/login":
                case "/api/user/createToken":
                case "/api/user/logout":
                    needsJsonResponseObject = false;
                    break;

                case "/api/user/session/get":
                    {
                        if (!TryValidateSession(context, out UserSession _))
                            throw new InvalidTokenWebServiceException("Invalid token or session expired.");

                        needsJsonResponseObject = false;
                    }
                    break;

                case "/api/dashboard/metrics/text":
                case "/api/zones/export":
                case "/api/allowed/export":
                case "/api/blocked/export":
                case "/api/settings/backup":
                case "/api/logs/download":
                case "/api/logs/export":
                    {
                        if (!TryValidateSession(context, out UserSession _))
                            throw new InvalidTokenWebServiceException("Invalid token or session expired.");

                        await next(context);
                    }
                    return;

                case "/api/dnsClient/healthCheck":
                    {
                        if (!TryValidateSession(context, out UserSession _))
                        {
                            IPAddress remoteAddress = GetRemoteEndPoint(context).Address;

                            if (!remoteAddress.Equals(IPAddress.Loopback) && !remoteAddress.Equals(IPAddress.IPv6Loopback))
                                throw new InvalidTokenWebServiceException("Invalid token or session expired.");

                            //allow unauthenticated call from localhost
                        }

                        needsJsonResponseObject = false;
                    }
                    break;

                default:
                    if (request.Path.Value.StartsWith("/api/", StringComparison.OrdinalIgnoreCase))
                    {
                        if (!TryValidateSession(context, out UserSession _))
                            throw new InvalidTokenWebServiceException("Invalid token or session expired.");

                        needsJsonResponseObject = true;
                    }
                    else if (request.Path.Value.StartsWith("/sso/", StringComparison.OrdinalIgnoreCase))
                    {
                        await next(context);
                        return;
                    }
                    else
                    {
                        HttpResponse response = context.Response;
                        response.StatusCode = StatusCodes.Status404NotFound;
                        response.ContentLength = 0;
                        response.Headers.CacheControl = "no-cache, no-store, must-revalidate";
                        response.Headers.Pragma = "no-cache";
                        response.Headers.Expires = "0";
                        return;
                    }

                    break;
            }

            using (MemoryStream mS = new MemoryStream(4096))
            {
                Utf8JsonWriter jsonWriter = new Utf8JsonWriter(mS);
                context.Items["jsonWriter"] = jsonWriter;

                jsonWriter.WriteStartObject();

                if (needsJsonResponseObject)
                {
                    jsonWriter.WritePropertyName("response");
                    jsonWriter.WriteStartObject();

                    await next(context);

                    // The old API's zone calls leave their zones to the save timer, so the change reaches porter.db
                    // here, before the response is written.
                    if (request.Path.StartsWithSegments("/api/zones", StringComparison.OrdinalIgnoreCase))
                        await _dnsServer.AuthZoneManager.SavePendingZonesAsync();

                    jsonWriter.WriteEndObject();
                }
                else
                {
                    await next(context);
                }

                jsonWriter.WriteString("server", _dnsServer.ServerDomain);
                jsonWriter.WriteString("status", "ok");

                jsonWriter.WriteEndObject();
                jsonWriter.Flush();

                mS.Position = 0;

                HttpResponse response = context.Response;

                response.Headers.CacheControl = "no-cache, no-store, must-revalidate";
                response.Headers.Pragma = "no-cache";
                response.Headers.Expires = "0";

                object apiFallback = context.Items["apiFallback"]; //check api fallback mark
                if (apiFallback is null)
                {
                    response.StatusCode = StatusCodes.Status200OK;
                    response.ContentType = "application/json; charset=utf-8";
                    response.ContentLength = mS.Length;

                    await mS.CopyToAsync(response.Body);
                }
                else
                {
                    response.StatusCode = StatusCodes.Status404NotFound;
                    response.ContentLength = 0;
                }
            }
        }

        private void WebServiceExceptionHandler(IApplicationBuilder exceptionHandlerApp)
        {
            exceptionHandlerApp.Run(async delegate (HttpContext context)
            {
                IExceptionHandlerPathFeature exceptionHandlerPathFeature = context.Features.Get<IExceptionHandlerPathFeature>();
                if (ApiV1.IsApiV1Path(exceptionHandlerPathFeature.Path))
                {
                    await ApiV1.WriteUnhandledAsync(context, this, exceptionHandlerPathFeature.Error);
                }
                else if (exceptionHandlerPathFeature.Path.StartsWith("/api/", StringComparison.Ordinal))
                {
                    Exception ex = exceptionHandlerPathFeature.Error;

                    HttpResponse response = context.Response;

                    response.StatusCode = StatusCodes.Status200OK;
                    response.Headers.CacheControl = "no-cache, no-store, must-revalidate";
                    response.Headers.Pragma = "no-cache";
                    response.Headers.Expires = "0";
                    response.ContentType = "application/json; charset=utf-8";

                    await using (Utf8JsonWriter jsonWriter = new Utf8JsonWriter(response.Body))
                    {
                        jsonWriter.WriteStartObject();

                        jsonWriter.WriteString("server", _dnsServer.ServerDomain);

                        if (ex is TwoFactorAuthRequiredWebServiceException)
                        {
                            jsonWriter.WriteString("status", "2fa-required");
                            jsonWriter.WriteString("errorMessage", ex.Message);
                        }
                        else if (ex is InvalidTokenWebServiceException)
                        {
                            jsonWriter.WriteString("status", "invalid-token");
                            jsonWriter.WriteString("errorMessage", ex.Message);
                        }
                        else
                        {
                            _log.Write(GetRemoteEndPoint(context), ex);

                            jsonWriter.WriteString("status", "error");
                            jsonWriter.WriteString("errorMessage", ex.Message);

                            if (ex.InnerException is not null)
                                jsonWriter.WriteString("innerErrorMessage", ex.InnerException.Message);
                        }

                        jsonWriter.WriteEndObject();
                    }
                }
            });
        }

        private static string GetAuthorizationToken(HttpRequest request)
        {
            StringValues authorization = request.Headers.Authorization;
            string token = null;

            foreach (string entry in authorization)
            {
                if (entry.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
                {
                    token = entry.Substring(7).Trim();
                    break;
                }
            }

            if (token is null)
                token = request.QueryOrForm("token");

            if (string.IsNullOrEmpty(token))
                return null;

            return token;
        }

        private bool TryValidateSession(HttpContext context, out UserSession session)
        {
            HttpRequest request = context.Request;

            session = _authManager.GetSession(GetAuthorizationToken(request));
            if ((session is null) || session.User.Disabled)
                return false;

            switch (session.Type)
            {
                case UserSessionType.Standard:
                case UserSessionType.ApiToken:
                case UserSessionType.SingleUse:
                    break;

                default:
                    //console sessions and /api/v1 tokens are keyed by a hash that must not work as a token
                    return false;
            }

            if (session.Type == UserSessionType.SingleUse)
            {
                //delete single use session immediately and continue
                _authManager.DeleteSession(session.Token);
            }
            else
            {
                if (session.HasExpired(_authManager.IdleTimeoutSeconds))
                {
                    _authManager.DeleteSession(session.Token);
                    _authManager.SaveSoon();
                    return false;
                }

                IPEndPoint remoteEP = GetRemoteEndPoint(context);

                session.UpdateLastSeen(remoteEP.Address, request.Headers.UserAgent);
                _authManager.SaveLastSeenLater();
            }

            context.Items["session"] = session;

            return true;
        }

        private User GetSessionUser(HttpContext context, bool standardOnly = false)
        {
            UserSession session = context.GetCurrentSession();

            if (standardOnly && (session.Type != UserSessionType.Standard))
                throw new DnsWebServiceException("Access was denied.");

            return session.User;
        }

        #endregion

        #region tls

        private void StartTlsCertificateUpdateTimer()
        {
            if (_tlsCertificateUpdateTimer is null)
            {
                _tlsCertificateUpdateTimer = new Timer(delegate (object state)
                {
                    if (!string.IsNullOrEmpty(_webServiceTlsCertificatePath))
                    {
                        string webServiceTlsCertificatePath = _log.ConvertToAbsolutePath(_webServiceTlsCertificatePath);

                        try
                        {
                            FileInfo fileInfo = new FileInfo(webServiceTlsCertificatePath);

                            // A renewed file replaces the stored certificate; a missing one leaves it in use.
                            if (fileInfo.Exists && !(_webServiceTlsCertificate?.CameFrom(fileInfo) ?? false))
                            {
                                StoredCertificate certificate = StoredCertificate.ReadFile(webServiceTlsCertificatePath, WebServiceTlsCertificateName);
                                LoadWebServiceTlsCertificate(certificate, _webServiceTlsCertificatePassword, webServiceTlsCertificatePath);
                                _webServiceTlsCertificate = certificate;
                                SaveSettingsSoon();
                            }
                        }
                        catch (Exception ex)
                        {
                            _log.Write("DNS Server encountered an error while updating Web Service TLS Certificate: " + webServiceTlsCertificatePath, ex);
                        }
                    }
                }, null, TLS_CERTIFICATE_UPDATE_TIMER_INITIAL_INTERVAL, TLS_CERTIFICATE_UPDATE_TIMER_INTERVAL);
            }
        }

        private void StopTlsCertificateUpdateTimer()
        {
            if (_tlsCertificateUpdateTimer is not null)
            {
                _tlsCertificateUpdateTimer.Dispose();
                _tlsCertificateUpdateTimer = null;
            }
        }

        /// <param name="source">Where the certificate came from, for the log.</param>
        private void LoadWebServiceTlsCertificate(StoredCertificate certificate, string tlsCertificatePassword, string source)
        {
            X509Certificate2Collection certificateCollection = certificate.Open(tlsCertificatePassword, WebServiceTlsCertificateName, out X509Certificate2 serverCertificate);

            List<SslApplicationProtocol> applicationProtocols = new List<SslApplicationProtocol>();

            if (_webServiceEnableHttp3)
                applicationProtocols.Add(new SslApplicationProtocol("h3"));

            if (IsHttp2Supported())
                applicationProtocols.Add(new SslApplicationProtocol("h2"));

            applicationProtocols.Add(new SslApplicationProtocol("http/1.1"));

            _webServiceSslServerAuthenticationOptions = new SslServerAuthenticationOptions
            {
                ApplicationProtocols = applicationProtocols,
                ServerCertificateContext = SslStreamCertificateContext.Create(serverCertificate, certificateCollection, false)
            };

            _log.Write("Web Service TLS certificate was loaded: " + source);
        }

        private void RemoveWebServiceTlsCertificate()
        {
            _webServiceSslServerAuthenticationOptions = null;

            _webServiceTlsCertificatePath = null;
            _webServiceTlsCertificatePassword = null;
            _webServiceTlsCertificate = null;

            StopTlsCertificateUpdateTimer();
        }

        public void SetWebServiceTlsCertificate(string webServiceTlsCertificatePath, string webServiceTlsCertificatePassword)
        {
            if (string.IsNullOrWhiteSpace(webServiceTlsCertificatePath))
                throw new ArgumentException("Web service TLS certificate path cannot be null or empty.", nameof(webServiceTlsCertificatePath));

            if (webServiceTlsCertificatePath.Length > 255)
                throw new ArgumentException("Web service TLS certificate path length cannot exceed 255 characters.", nameof(webServiceTlsCertificatePath));

            if (webServiceTlsCertificatePassword?.Length > 255)
                throw new ArgumentException("Web service TLS certificate password length cannot exceed 255 characters.", nameof(webServiceTlsCertificatePassword));

            webServiceTlsCertificatePath = _log.ConvertToAbsolutePath(webServiceTlsCertificatePath);

            // The file is read once here; porter.db keeps what it held, and a start loads it from there.
            StoredCertificate certificate = StoredCertificate.ReadFile(webServiceTlsCertificatePath, WebServiceTlsCertificateName);
            LoadWebServiceTlsCertificate(certificate, webServiceTlsCertificatePassword, webServiceTlsCertificatePath);

            _webServiceTlsCertificate = certificate;
            _webServiceTlsCertificatePath = _log.ConvertToRelativePath(webServiceTlsCertificatePath);
            _webServiceTlsCertificatePassword = webServiceTlsCertificatePassword;

            StartTlsCertificateUpdateTimer();
        }

        /// <returns>Whether a certificate was made, which porter.db doesn't hold yet.</returns>
        private bool CheckAndLoadSelfSignedCertificate(bool forceGenerateNew, bool throwException)
        {
            bool made = false;

            if (_webServiceUseSelfSignedTlsCertificate)
            {
                // Making a key is skipped until HTTPS is on, so choosing the option alone makes no certificate.
                if (!_webServiceEnableTls)
                    return false;

                if (forceGenerateNew || (_selfSignedTlsCertificate is null))
                {
                    RSA rsa = RSA.Create(2048);
                    CertificateRequest req = new CertificateRequest("cn=" + _dnsServer.ServerDomain, rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);

                    SubjectAlternativeNameBuilder san = new SubjectAlternativeNameBuilder();
                    bool sanAdded = false;

                    foreach (IPAddress localAddress in _webServiceLocalAddresses)
                    {
                        if (localAddress.Equals(IPAddress.IPv6Any) || localAddress.Equals(IPAddress.Any))
                            continue;

                        san.AddIpAddress(localAddress);
                        sanAdded = true;
                    }

                    if (sanAdded)
                        req.CertificateExtensions.Add(san.Build());

                    X509Certificate2 cert = req.CreateSelfSigned(DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddYears(5));

                    _selfSignedTlsCertificate = new StoredCertificate(cert.Export(X509ContentType.Pkcs12, null as string), null);
                    made = true;
                }

                if ((_webServiceSslServerAuthenticationOptions is null) || string.IsNullOrEmpty(_webServiceTlsCertificatePath))
                {
                    try
                    {
                        LoadWebServiceTlsCertificate(_selfSignedTlsCertificate, null, "self signed certificate");

                        if (!forceGenerateNew)
                        {
                            if (_webServiceSslServerAuthenticationOptions.ServerCertificateContext.TargetCertificate.NotAfter < DateTime.UtcNow.AddYears(1))
                            {
                                _log.Write("Web Service TLS self signed certificate is nearing expiration and will be regenerated.");
                                made |= CheckAndLoadSelfSignedCertificate(true, throwException); //force generate new cert
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        _log.Write("DNS Server encountered an error while loading self signed Web Service TLS certificate.", ex);

                        if (throwException)
                            throw;
                    }
                }
            }
            else
            {
                _selfSignedTlsCertificate = null;
            }

            return made;
        }

        #endregion

        #region public

        public async Task StartAsync(bool throwIfBindFails = false)
        {
            if (_disposed)
                ObjectDisposedException.ThrowIf(_disposed, this);

            if (_isRunning)
                throw new DnsWebServiceException("The DNS web service is already running.");

            try
            {
                // Migrates the databases before anything reads them, and fails the start when a migration fails.
                DataStore data = await DataStore.OpenAsync(_configFolder, CancellationToken.None);

                //init dns server
                _dnsServer = new DnsServer(_configFolder, Path.Combine(_appFolder, "dohwww"), _log);

                //init dhcp server
                _dhcpServer = new DhcpServer(Path.Combine(_configFolder, "scopes"), _log);
                _dhcpServer.DnsServer = _dnsServer;
                _dhcpServer.AuthManager = _authManager;

                if (DhcpNetwork is not null)
                    _dhcpServer.Network = DhcpNetwork;

                // Loads the log, console, and DNS settings, importing upstream's files the first time, and fails the
                // start on damaged settings. It goes first so everything after logs where the settings say.
                _settings = new SettingsStorage(_configFolder, _log, _dnsServer, this);
                await _settings.OpenAsync(data.Porter, CancellationToken.None);

                // Imports upstream's auth.config the first time, and fails the start on damaged auth data.
                await _authManager.OpenAsync(data.Porter, CancellationToken.None);

                //load all dns applications
                await _dnsServer.DnsApplicationManager.LoadAllApplicationsAsync();

                // Loads the zones, importing upstream's zone files the first time, and fails the start on a zone file
                // it can't import or damaged zone data.
                await _dnsServer.AuthZoneManager.OpenAsync(data.Porter, CancellationToken.None);

                // After the zones load, which replaces every zone in memory.
                if (_settings.MadeDefaultConsoleSettings)
                    await CreateForwarderZoneToDisableDnssecForNTPAsync();

                await InspectAndFixZonePermissionsAsync();

                //load allowed zone and blocked zone files
                _dnsServer.AllowedZoneManager.LoadAllowedZoneFile();
                _dnsServer.BlockedZoneManager.LoadBlockedZoneFile();
                _dnsServer.BlockListZoneManager.LoadConfigFile();

                //start web service
                if (throwIfBindFails)
                    await StartWebServiceAsync(false);
                else
                    await TryStartWebServiceAsync([IPAddress.Any, IPAddress.IPv6Any], 5380, 53443);

                //start dns and dhcp
                await _dnsServer.StartAsync(throwIfBindFails);
                _dhcpServer.Start();

                await StartDeviceRegistriesAsync(data);

                _log.Write("DNS Server (v" + _currentVersion.ToString() + ") was started successfully.");
                _isRunning = true;
            }
            catch (Exception ex)
            {
                _log.Write("Failed to start DNS Server (v" + _currentVersion.ToString() + ").", ex);

                // Without its settings the log writes nowhere, so a start that failed before they loaded says why here.
                if (!_log.SettingsLoaded)
                    Console.WriteLine("Failed to start DNS Server (v" + _currentVersion.ToString() + "): " + ex);

                throw;
            }
        }

        public async Task StopAsync()
        {
            if (!_isRunning || _disposed)
                return;

            try
            {
                //stop web service
                await StopWebServiceAsync();

                await StopDeviceRegistriesAsync();

                // Writes a change still waiting on the timer, such as a renewed certificate.
                await DisposeSettingsAsync();

                //stop dhcp
                _dhcpServer?.Dispose();

                //stop dns & save cache to disk
                if (_dnsServer is not null)
                    await _dnsServer.DisposeAsync();

                // Writes last-seen times and any grants DHCP or startup made.
                await _authManager.FlushAsync();

                _log.Write("DNS Server (v" + _currentVersion.ToString() + ") was stopped successfully.");
                _isRunning = false;
            }
            catch (Exception ex)
            {
                _log.Write("Failed to stop DNS Server (v" + _currentVersion.ToString() + ").", ex);
                throw;
            }
        }

        #endregion

        #region properties

        public DateTime UpTimeStamp
        { get { return _uptimestamp; } }

        public string ConfigFolder
        { get { return _configFolder; } }

        public string Version
        { get { return GetCleanVersion(_currentVersion); } }

        public int WebServiceHttpPort
        { get { return _webServiceHttpPort; } }

        public int WebServiceTlsPort
        { get { return _webServiceTlsPort; } }

        public bool IsWebServiceTlsEnabled
        {
            get
            {
                return _webServiceEnableTls && (_webServiceUseSelfSignedTlsCertificate || !string.IsNullOrEmpty(_webServiceTlsCertificatePath)) && (_webServiceSslServerAuthenticationOptions is not null);
            }
        }

        #endregion
    }
}
