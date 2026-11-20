#nullable enable

using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Threading.Tasks;
using DnsServerCore.Api;
using DnsServerCore.Auth;

namespace DnsServerCore;

public sealed partial class DnsWebService
{
    Task IApiHost.BackupAsync(Stream zip, BackupParts parts)
    {
        CreatePartFolders();

        // The engine backs up the files, and a change waits a few seconds before it reaches its file.
        bool settings = parts.HasFlag(BackupParts.Settings);
        if (settings)
        {
            _dnsServer.SaveConfigFile(immediately: true);

            lock (_saveLock)
            {
                SaveConfigFileInternal();
                _pendingSave = false;
            }
        }

        if (parts.HasFlag(BackupParts.Zones))
            _dnsServer.AuthZoneManager.SavePendingZoneFiles();

        if (parts.HasFlag(BackupParts.SignIn))
            _authManager.SaveConfigFile(immediately: true);

        return BackupConfigAsync(
            zip,
            authConfig: parts.HasFlag(BackupParts.SignIn),
            webServiceSettings: settings,
            dnsSettings: settings,
            logSettings: settings,
            zones: parts.HasFlag(BackupParts.Zones),
            allowedZones: false,
            blockedZones: false,
            blockLists: false,
            apps: parts.HasFlag(BackupParts.Apps),
            scopes: parts.HasFlag(BackupParts.Dhcp),
            stats: false,
            logs: false
        );
    }

    async Task<bool> IApiHost.RestoreAsync(Stream zip, BackupParts parts, UserSession? caller)
    {
        IReadOnlyList<IPAddress> oldAddresses = _webServiceLocalAddresses;
        int oldHttpPort = _webServiceHttpPort;
        int oldTlsPort = _webServiceTlsPort;
        bool settings = parts.HasFlag(BackupParts.Settings);

        CreatePartFolders();

        bool signInChanged = await RestoreConfigAsync(
            zip,
            authConfig: parts.HasFlag(BackupParts.SignIn),
            webServiceSettings: settings,
            dnsSettings: settings,
            logSettings: settings,
            zones: parts.HasFlag(BackupParts.Zones),
            allowedZones: false,
            blockedZones: false,
            blockLists: false,
            apps: parts.HasFlag(BackupParts.Apps),
            scopes: parts.HasFlag(BackupParts.Dhcp),
            stats: false,
            logs: false,
            deleteExistingFiles: true,
            implantSession: caller
        );

        bool restartWebService = settings || signInChanged;
        if (restartWebService)
            RestartService(settings, restartWebService, oldAddresses, oldHttpPort, oldTlsPort);

        return restartWebService;
    }

    /// <summary>
    /// The engine lists each part's folder when it backs up or restores it, and a server that never used the part
    /// may not have made it yet.
    /// </summary>
    private void CreatePartFolders()
    {
        foreach (string folder in (string[])["zones", "scopes", "apps"])
            Directory.CreateDirectory(Path.Combine(_configFolder, folder));
    }
}
