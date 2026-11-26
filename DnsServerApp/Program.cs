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

using DnsServerCore;
using System;
using System.Threading;
using System.Threading.Tasks;
using System.Runtime.InteropServices;

namespace DnsServerApp
{
    sealed class Program
    {
        private static volatile bool s_stopping;
        private static volatile bool s_restart;

        // The exit and SIGTERM handlers wait on these after Main returns, so they live as long as the process.
        private static readonly ManualResetEvent s_waitHandle = new ManualResetEvent(false);
        private static readonly ManualResetEvent s_exitHandle = new ManualResetEvent(false);

        static async Task Main(string[] args)
        {
            bool throwIfBindFails = false;
            bool isPortableApp = false; //true if logs folder should be inside the config folder else will use OS specific log folder path
            string? configFolder = null;

            foreach (string arg in args)
            {
                switch (arg)
                {
                    case "--icu-test":
                        _ = System.Globalization.CultureInfo.CurrentCulture;
                        return;

                    case "--stop-if-bind-fails":
                        throwIfBindFails = true;
                        break;

                    case "--portable-app":
                        isPortableApp = true;
                        break;

                    default:
                        configFolder = arg;
                        break;
                }
            }

            DnsWebService? service = null;
            PosixSignalRegistration? psr = null;

            try
            {
                if (!isPortableApp)
                    isPortableApp = configFolder is null; //no config folder specified so run as portable app

                Console.CancelKeyPress += delegate (object? sender, ConsoleCancelEventArgs e)
                {
                    e.Cancel = true;
                    s_stopping = true;
                    s_waitHandle.Set();
                };

                AppDomain.CurrentDomain.ProcessExit += delegate (object? sender, EventArgs e)
                {
                    s_stopping = true;
                    s_waitHandle.Set();
                    s_exitHandle.WaitOne();
                };

                if (Environment.OSVersion.Platform == PlatformID.Unix)
                {
                    psr = PosixSignalRegistration.Create(PosixSignal.SIGTERM, delegate (PosixSignalContext context)
                    {
                        s_stopping = true;
                        s_waitHandle.Set();
                        s_exitHandle.WaitOne();
                    });
                }

                // A restore stages its files and asks for a restart. Disposing the service and starting a new one
                // on the same folder is that restart: the new one swaps the staged files in before it opens them.
                while (true)
                {
                    s_restart = false;
                    service = new DnsWebService(isPortableApp, configFolder);
                    service.RestartRequested += delegate ()
                    {
                        s_restart = true;
                        s_waitHandle.Set();
                    };

                    await service.StartAsync(throwIfBindFails);

                    string serviceUrl;

                    if (service.IsWebServiceTlsEnabled)
                        serviceUrl = $"https://{Environment.MachineName.ToLowerInvariant()}:{service.WebServiceTlsPort}";
                    else
                        serviceUrl = $"http://{Environment.MachineName.ToLowerInvariant()}:{service.WebServiceHttpPort}";

                    Console.WriteLine($"PorterDNS was started successfully.\r\nStarted on: {service.UpTimeStamp.ToLocalTime()} Local Time\r\nUsing config folder: {service.ConfigFolder}\r\n\r\nNote: Open {serviceUrl} in web browser to access the web UI.\r\n\r\nPress [CTRL + C] to stop...");

                    s_waitHandle.WaitOne();

                    if (s_stopping || !s_restart)
                        break;

                    Console.WriteLine("\r\nPorterDNS is restarting to apply a restored backup...");
                    await service.DisposeAsync();
                    service = null;

                    // A stop signal that arrived during the dispose set the handle again, and must not be lost.
                    if (s_stopping)
                        break;

                    s_waitHandle.Reset();
                    if (s_stopping)
                        break;
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine(ex.ToString());

                // A restart policy of on-failure reads the exit code, so a failed start must not exit with 0.
                Environment.ExitCode = 1;
            }
            finally
            {
                Console.WriteLine("\r\nPorterDNS is stopping...");

                if (service is not null)
                    await service.DisposeAsync();

                psr?.Dispose();

                Console.WriteLine("PorterDNS was stopped successfully.");
                s_exitHandle.Set();
            }
        }
    }
}
