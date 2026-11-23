using System;
using System.Collections;
using System.Collections.Generic;
using System.Net;
using System.Reflection;
using System.Threading.Tasks;
using DnsServerCore.Api;
using DnsServerCore.Data;
using DnsServerCore.Dns;
using DnsServerCore.Settings;
using Xunit;

namespace DnsServerCore.Tests.Config;

/// <summary>
/// The log, the console's settings, and the DNS server, with porter.db's settings loaded or imported into them as a
/// start does it, but nothing listening.
/// </summary>
internal sealed class SettingsRig : IAsyncDisposable
{
    private SettingsRig(DnsWebService webService, DnsServer server, SettingsStorage storage)
    {
        WebService = webService;
        Server = server;
        Storage = storage;
    }

    /// <summary>Not started: it holds the console's settings and the log.</summary>
    public DnsWebService WebService { get; }

    public LogManager Log => ((IApiHost)WebService).Log;

    public DnsServer Server { get; }

    public SettingsStorage Storage { get; }

    /// <param name="portable">Whether a first start's default log folder is under the config folder.</param>
    public static async Task<SettingsRig> OpenAsync(ConfigFolder folder, bool portable = false)
    {
        DnsWebService webService = new(portable, folder.Path);
        DnsServer server = ServerConfigCompatibilityTests.NewServer(folder, ((IApiHost)webService).Log);
        SettingsStorage storage = new(folder.Path, ((IApiHost)webService).Log, server, webService);

        try
        {
            DataStore data = await DataStore.OpenAsync(folder.Path, TestContext.Current.CancellationToken);
            await storage.OpenAsync(data.Porter, TestContext.Current.CancellationToken);
        }
        catch
        {
            await storage.DisposeAsync();
            await server.DisposeAsync();
            await webService.DisposeAsync();
            throw;
        }

        return new SettingsRig(webService, server, storage);
    }

    /// <summary>Every setting the three hold now, as porter.db would get them.</summary>
    public StoredSettings Capture() =>
        new(Server.CaptureSettings(), WebService.CaptureConsoleSettings(), Log.CaptureSettings());

    public async ValueTask DisposeAsync()
    {
        await Storage.DisposeAsync();
        await Server.DisposeAsync();
        await WebService.DisposeAsync();
    }

    /// <summary>
    /// Every field of every row, one line each, named by its path, so two sets of settings compare equal exactly when
    /// they hold the same values. Times are to the millisecond, as porter.db keeps them.
    /// </summary>
    public static List<string> Describe(StoredSettings settings)
    {
        List<string> lines = [];
        Add(lines, "settings", settings);
        return lines;
    }

    private static void Add(List<string> lines, string path, object? value)
    {
        switch (value)
        {
            case null:
                lines.Add(path + " = null");
                return;

            case string or bool or long or IPAddress:
                lines.Add(path + " = " + value);
                return;

            case DateTimeOffset at:
                lines.Add(path + " = " + at.ToUnixTimeMilliseconds());
                return;

            case byte[] bytes:
                lines.Add(path + " = " + Convert.ToHexString(bytes));
                return;

            case IEnumerable items:
                int count = 0;
                foreach (object? item in items)
                    Add(lines, path + "[" + count++ + "]", item);

                if (count == 0)
                    lines.Add(path + " = []");

                return;

            default:
                const BindingFlags Properties = BindingFlags.Public | BindingFlags.Instance;
                foreach (PropertyInfo property in value.GetType().GetProperties(Properties))
                    Add(lines, path + "." + property.Name, property.GetValue(value));

                return;
        }
    }
}
