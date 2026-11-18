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

using DnsServerCore.ApplicationCommon;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using TechnitiumLibrary;

namespace DnsServerCore.Dns.Applications
{
    public sealed class DnsApplicationManager : IDisposable
    {
        #region variables

        readonly DnsServer _dnsServer;

        readonly string _appsPath;

        readonly ConcurrentDictionary<string, DnsApplication> _applications = new ConcurrentDictionary<string, DnsApplication>();

        IReadOnlyList<IDnsRequestController> _dnsRequestControllers = [];
        IReadOnlyList<IDnsAuthoritativeRequestHandler> _dnsAuthoritativeRequestHandlers = [];
        IReadOnlyList<IDnsRequestBlockingHandler> _dnsRequestBlockingHandlers = [];
        IReadOnlyList<IDnsQueryLogger> _dnsQueryLoggers = [];
        IReadOnlyList<IDnsPostProcessor> _dnsPostProcessors = [];

        SemaphoreSlim _opsLock = new SemaphoreSlim(1, 1);

        #endregion

        #region constructor

        public DnsApplicationManager(DnsServer dnsServer)
        {
            _dnsServer = dnsServer;

            _appsPath = Path.Combine(_dnsServer.ConfigFolder, "apps");

            if (!Directory.Exists(_appsPath))
                Directory.CreateDirectory(_appsPath);
        }

        #endregion

        #region IDisposable

        bool _disposed;

        private void Dispose(bool disposing)
        {
            if (_disposed)
                return;

            if (disposing)
            {
                if (_applications != null)
                    UnloadAllApplicationsAsync().Sync();

                if (_opsLock is not null)
                {
                    _opsLock.Dispose();
                    _opsLock = null;
                }
            }

            _disposed = true;
        }

        public void Dispose()
        {
            Dispose(true);
        }

        #endregion

        #region private

        private async Task<DnsApplication> LoadApplicationAsync(string applicationFolder, bool refreshAppObjectList)
        {
            string applicationName = Path.GetFileName(applicationFolder);

            DnsApplication application = new DnsApplication(new InternalDnsServer(_dnsServer, applicationName, applicationFolder), applicationName);

            await application.InitializeAsync();

            if (!_applications.TryAdd(application.Name, application))
            {
                application.Dispose();
                throw new DnsServerException("DNS application already exists: " + application.Name);
            }

            application.ConfigUpdated += Application_ConfigUpdated;

            if (refreshAppObjectList)
                RefreshAppObjectLists();

            return application;
        }

        private void UnloadApplication(string applicationName)
        {
            if (!_applications.TryRemove(applicationName, out DnsApplication removedApp))
                throw new DnsServerException("DNS application does not exists: " + applicationName);

            RefreshAppObjectLists();

            removedApp.ConfigUpdated -= Application_ConfigUpdated;
            removedApp.Dispose();
        }

        private void Application_ConfigUpdated(object sender, EventArgs e)
        {
            //refresh app objects to allow sorting them as per app preference
            RefreshAppObjectLists();
        }

        private void RefreshAppObjectLists()
        {
            List<IDnsRequestController> dnsRequestControllers = new List<IDnsRequestController>(1);
            List<IDnsAuthoritativeRequestHandler> dnsAuthoritativeRequestHandlers = new List<IDnsAuthoritativeRequestHandler>(1);
            List<IDnsRequestBlockingHandler> dnsRequestBlockingHandlers = new List<IDnsRequestBlockingHandler>(1);
            List<IDnsQueryLogger> dnsQueryLoggers = new List<IDnsQueryLogger>(1);
            List<IDnsPostProcessor> dnsPostProcessors = new List<IDnsPostProcessor>(1);

            foreach (KeyValuePair<string, DnsApplication> application in _applications)
            {
                foreach (KeyValuePair<string, IDnsRequestController> controller in application.Value.DnsRequestControllers)
                    dnsRequestControllers.Add(controller.Value);

                foreach (KeyValuePair<string, IDnsAuthoritativeRequestHandler> handler in application.Value.DnsAuthoritativeRequestHandlers)
                    dnsAuthoritativeRequestHandlers.Add(handler.Value);

                foreach (KeyValuePair<string, IDnsRequestBlockingHandler> blocker in application.Value.DnsRequestBlockingHandler)
                    dnsRequestBlockingHandlers.Add(blocker.Value);

                foreach (KeyValuePair<string, IDnsQueryLogger> logger in application.Value.DnsQueryLoggers)
                    dnsQueryLoggers.Add(logger.Value);

                foreach (KeyValuePair<string, IDnsPostProcessor> processor in application.Value.DnsPostProcessors)
                    dnsPostProcessors.Add(processor.Value);
            }

            //sort app objects by preference
            dnsRequestControllers.Sort(CompareApps);
            dnsAuthoritativeRequestHandlers.Sort(CompareApps);
            dnsRequestBlockingHandlers.Sort(CompareApps);
            dnsQueryLoggers.Sort(CompareApps);
            dnsPostProcessors.Sort(CompareApps);

            _dnsRequestControllers = dnsRequestControllers;
            _dnsAuthoritativeRequestHandlers = dnsAuthoritativeRequestHandlers;
            _dnsRequestBlockingHandlers = dnsRequestBlockingHandlers;
            _dnsQueryLoggers = dnsQueryLoggers;
            _dnsPostProcessors = dnsPostProcessors;
        }

        private static int CompareApps<T>(T x, T y)
        {
            int xp;
            int yp;

            if (x is IDnsApplicationPreference xpref)
                xp = xpref.Preference;
            else
                xp = 100;

            if (y is IDnsApplicationPreference ypref)
                yp = ypref.Preference;
            else
                yp = 100;

            return xp.CompareTo(yp);
        }

        #endregion

        #region public

        public async Task UnloadAllApplicationsAsync()
        {
            await _opsLock.WaitAsync();
            try
            {
                foreach (KeyValuePair<string, DnsApplication> application in _applications)
                {
                    try
                    {
                        application.Value.Dispose();
                    }
                    catch (Exception ex)
                    {
                        _dnsServer.LogManager.Write(ex);
                    }
                }

                _applications.Clear();
                _dnsRequestControllers = Array.Empty<IDnsRequestController>();
                _dnsAuthoritativeRequestHandlers = Array.Empty<IDnsAuthoritativeRequestHandler>();
                _dnsRequestBlockingHandlers = Array.Empty<IDnsRequestBlockingHandler>();
                _dnsQueryLoggers = Array.Empty<IDnsQueryLogger>();
                _dnsPostProcessors = Array.Empty<IDnsPostProcessor>();
            }
            finally
            {
                _opsLock.Release();
            }
        }

        public async Task LoadAllApplicationsAsync()
        {
            await UnloadAllApplicationsAsync();

            await _opsLock.WaitAsync();
            try
            {
                List<Task> tasks = new List<Task>();

                foreach (string applicationFolder in Directory.GetDirectories(_appsPath))
                {
                    tasks.Add(Task.Run(async delegate ()
                    {
                        try
                        {
                            _dnsServer.LogManager.Write("DNS Server is loading DNS application: " + Path.GetFileName(applicationFolder));

                            _ = await LoadApplicationAsync(applicationFolder, false);

                            _dnsServer.LogManager.Write("DNS Server successfully loaded DNS application: " + Path.GetFileName(applicationFolder));
                        }
                        catch (Exception ex)
                        {
                            _dnsServer.LogManager.Write("DNS Server failed to load DNS application: " + Path.GetFileName(applicationFolder), ex);
                        }
                    }));
                }

                await Task.WhenAll(tasks);

                RefreshAppObjectLists();
            }
            finally
            {
                _opsLock.Release();
            }
        }

        public async Task<DnsApplication> InstallApplicationAsync(string applicationName, Stream appZipStream)
        {
            await _opsLock.WaitAsync();
            try
            {
                foreach (char invalidChar in Path.GetInvalidFileNameChars())
                {
                    if (applicationName.Contains(invalidChar))
                        throw new DnsServerException("The application name contains an invalid character: " + invalidChar);
                }

                if (_applications.ContainsKey(applicationName))
                    throw new DnsServerException("DNS application already exists: " + applicationName);

                string applicationFolder = Path.GetFullPath(Path.Combine(_appsPath, applicationName));
                if (!applicationFolder.StartsWith(_appsPath + Path.DirectorySeparatorChar, Environment.OSVersion.Platform == PlatformID.Win32NT ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                    throw new DnsServerException("The application name is invalid: " + applicationName);

                if (Directory.Exists(applicationFolder))
                    Directory.Delete(applicationFolder, true);

                Directory.CreateDirectory(applicationFolder);

                //keep a copy of the zip file in the application folder for transferring to other nodes
                await using (FileStream zipCopyStream = new FileStream(Path.Combine(applicationFolder, applicationName + ".zip"), FileMode.Create, FileAccess.ReadWrite))
                {
                    await appZipStream.CopyToAsync(zipCopyStream);

                    zipCopyStream.Position = 0;

                    await using (ZipArchive appZip = new ZipArchive(zipCopyStream, ZipArchiveMode.Read, false, Encoding.UTF8))
                    {
                        try
                        {
                            await appZip.ExtractToDirectoryAsync(applicationFolder, true);

                            return await LoadApplicationAsync(applicationFolder, true);
                        }
                        catch
                        {
                            await appZip.DisposeAsync();

                            if (Directory.Exists(applicationFolder))
                                Directory.Delete(applicationFolder, true);

                            throw;
                        }
                    }
                }
            }
            finally
            {
                _opsLock.Release();
            }
        }

        public async Task<DnsApplication> UpdateApplicationAsync(string applicationName, Stream appZipStream)
        {
            await _opsLock.WaitAsync();
            try
            {
                if (!_applications.ContainsKey(applicationName))
                    throw new DnsServerException("DNS application does not exists: " + applicationName);

                string applicationFolder = Path.Combine(_appsPath, applicationName);

                //keep a copy of the zip file in the application folder for transferring to other nodes
                await using (FileStream zipCopyStream = new FileStream(Path.Combine(applicationFolder, applicationName + ".zip"), FileMode.Create, FileAccess.ReadWrite))
                {
                    await appZipStream.CopyToAsync(zipCopyStream);

                    zipCopyStream.Position = 0;

                    await using (ZipArchive appZip = new ZipArchive(zipCopyStream, ZipArchiveMode.Read, false, Encoding.UTF8))
                    {
                        UnloadApplication(applicationName);

                        foreach (ZipArchiveEntry entry in appZip.Entries)
                        {
                            string filePath = Path.GetFullPath(Path.Combine(applicationFolder, entry.FullName));
                            if (!filePath.StartsWith(applicationFolder + Path.DirectorySeparatorChar, Environment.OSVersion.Platform == PlatformID.Win32NT ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                                throw new IOException("Extracting Zip entry would have resulted in a file outside the specified destination directory.");

                            if ((entry.Name == "dnsApp.config") && File.Exists(filePath))
                                continue; //avoid overwriting existing config file

                            if ((entry.Length == 0) && (entry.Name.Length == 0) && entry.FullName.EndsWith('/'))
                            {
                                //directory entry
                                Directory.CreateDirectory(filePath);
                            }
                            else
                            {
                                //file entry
                                Directory.CreateDirectory(Path.GetDirectoryName(filePath));

                                await entry.ExtractToFileAsync(filePath, true);
                            }
                        }

                        return await LoadApplicationAsync(applicationFolder, true);
                    }
                }
            }
            finally
            {
                _opsLock.Release();
            }
        }

        public async Task UninstallApplicationAsync(string applicationName)
        {
            await _opsLock.WaitAsync();
            try
            {
                if (_applications.TryRemove(applicationName, out DnsApplication removedApp))
                {
                    RefreshAppObjectLists();

                    removedApp.ConfigUpdated -= Application_ConfigUpdated;
                    removedApp.Dispose();

                    if (Directory.Exists(removedApp.DnsServer.ApplicationFolder))
                    {
                        try
                        {
                            Directory.Delete(removedApp.DnsServer.ApplicationFolder, true);
                        }
                        catch (Exception ex)
                        {
                            _dnsServer.LogManager.Write(ex);
                        }
                    }
                }
            }
            finally
            {
                _opsLock.Release();
            }
        }

        #endregion

        #region properties

        public IReadOnlyDictionary<string, DnsApplication> Applications
        { get { return _applications; } }

        public IReadOnlyList<IDnsRequestController> DnsRequestControllers
        { get { return _dnsRequestControllers; } }

        public IReadOnlyList<IDnsAuthoritativeRequestHandler> DnsAuthoritativeRequestHandlers
        { get { return _dnsAuthoritativeRequestHandlers; } }

        public IReadOnlyList<IDnsRequestBlockingHandler> DnsRequestBlockingHandlers
        { get { return _dnsRequestBlockingHandlers; } }

        public IReadOnlyList<IDnsQueryLogger> DnsQueryLoggers
        { get { return _dnsQueryLoggers; } }

        public IReadOnlyList<IDnsPostProcessor> DnsPostProcessors
        { get { return _dnsPostProcessors; } }

        #endregion
    }
}
