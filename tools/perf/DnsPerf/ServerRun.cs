using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using DnsServerCore;
using DnsServerCore.Dns;
using DnsServerCore.Tests.EndToEnd;
using TechnitiumLibrary.Net;
using TechnitiumLibrary.Net.Dns;

namespace DnsPerf;

/// <summary>
/// Starts DnsServerApp as its own process on a throwaway config folder, listening on loopback ports
/// and forwarding to an in-process fake upstream, then measures it idle and under load.
/// </summary>
internal static class ServerRun
{
    private const string UpstreamAddress = "198.51.100.1";
    private const uint UpstreamTtl = 300;

    // High enough that no client in a run reaches it, so the check runs and drops nothing.
    private const int QpmLimit = 100_000_000;

    private static readonly TimeSpan Settle = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan BlockListLoad = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan RefreshWait = TimeSpan.FromSeconds(120);

    public static async Task<int> RunAsync(Options options, CancellationToken cancellationToken)
    {
        string app = Path.GetFullPath(options.String("app") ?? DefaultApp());
        int perCoreOption = options.Int("resolutions-per-core", 0);
        ushort? perCore = perCoreOption > 0 ? (ushort)perCoreOption : null;
        TimeSpan upstreamDelay = TimeSpan.FromMilliseconds(options.Double("upstream-delay", 0));
        TimeSpan idle = options.Seconds("idle", 10);
        bool printSamples = options.Flag("samples");
        bool cacheEntries = options.Flag("cache-entries");
        int blockList = options.Int("block-list", 0);
        double refreshAt = options.Double("refresh-at", 0);
        bool noHistory = options.Flag("no-history");
        if ((refreshAt > 0) && (blockList == 0))
            throw new ArgumentException("--refresh-at needs --block-list.");

        int dnsPort = LoopbackPorts.Free();
        int webPort = LoopbackPorts.Free();
        while (webPort == dnsPort)
            webPort = LoopbackPorts.Free();

        IPEndPoint dns = new(IPAddress.Loopback, dnsPort);
        LoadOptions load = Program.LoadOptionsFrom(options, dns);
        options.ThrowIfUnread();

        if (!File.Exists(app))
        {
            await Console.Error.WriteLineAsync($"{app} not found. Build it first:");
            await Console.Error.WriteLineAsync("  dotnet build DnsServerApp/DnsServerApp.csproj -c Release");
            return 1;
        }

        await using FakeUpstream upstream = new();
        upstream.AnswerEveryName(UpstreamAddress, UpstreamTtl);
        upstream.ResponseDelay = upstreamDelay;

        using BlockListServer? lists = blockList > 0
            ? new BlockListServer(Enumerable.Range(0, blockList).Select(BlockedName))
            : null;

        DirectoryInfo folder = Directory.CreateTempSubdirectory("porter-perf-");
        try
        {
            (ushort resolutionsPerCore, long cacheLimit) =
                await WriteConfigAsync(folder.FullName, dns, upstream.EndPoint, perCore, lists?.Url, load.Clients > 0);

            string adminPassword = Guid.NewGuid().ToString("N");
            using ServerProcess server =
                await ServerProcess.StartAsync(app, folder.FullName, webPort, adminPassword, cancellationToken);
            using ResourceSampler sampler = new(server.Id);
            if (noHistory)
            {
                using ApiClient admin = await ApiClient.SignInAsync(webPort, adminPassword, cancellationToken);
                await admin.TurnOffQueryHistoryAsync(cancellationToken);
            }

            await using CacheEntrySampler? entries = cacheEntries
                ? await CacheEntrySampler.SignInAsync(webPort, adminPassword, printSamples, cancellationToken)
                : null;

            int warmed = LoadGenerator.Warm(dns, load.HotNames, load.Timeout);
            if (warmed < load.HotNames)
            {
                await Console.Error.WriteLineAsync(
                    $"Only {warmed} of {load.HotNames} hot names were answered. Server output:"
                );
                await Console.Error.WriteLineAsync(server.Output);
                return 1;
            }

            if (blockList > 0 && !LoadGenerator.WaitUntilBlocked(dns, BlockedName, BlockListLoad, load.Timeout))
            {
                await Console.Error.WriteLineAsync(
                    $"The block list did not load within {BlockListLoad.TotalSeconds:0} s."
                );
                return 1;
            }

            await Task.Delay(Settle, cancellationToken);
            ResourceSample idleStart = sampler.Read();
            await Task.Delay(idle, cancellationToken);
            ResourceSample idleEnd = sampler.Read();

            long upstreamBefore = upstream.TotalQueries;
            TimeSpan toolCpuBefore = Process.GetCurrentProcess().TotalProcessorTime;
            MachineSample machineBefore = MachineSample.Read();
            using LoadSampling sampling = new(sampler, printSamples);
            entries?.Start();

            // The load window ends with the last query sent, not after the wait for late replies.
            ResourceSample loadEnd = default;
            TimeSpan toolCpu = default;
            MachineSample machineAfter = default;
            void SendFinished()
            {
                loadEnd = sampling.Stop();
                toolCpu = Process.GetCurrentProcess().TotalProcessorTime - toolCpuBefore;
                machineAfter = MachineSample.Read();
                entries?.StopAsync().Wait(cancellationToken);
            }

            long loadStart = Stopwatch.GetTimestamp();
            Task<(long Start, long End)>? refresh = refreshAt > 0
                ? RefreshDuringLoadAsync(webPort, adminPassword, TimeSpan.FromSeconds(refreshAt), cancellationToken)
                : null;

            LoadResult result = await Task.Run(
                () => LoadGenerator.Run(load, SendFinished, cancellationToken),
                cancellationToken
            );

            Report.Load(load, result);
            if (refresh is not null)
                ReportRefresh(result, loadStart, await refresh);

            int cores = Environment.ProcessorCount;
            Report.Line($"server: pid {server.Id}, {cores} cores, {resolutionsPerCore} resolutions per core");
            Report.Line($"  query history {(noHistory ? "off" : "on")}");
            if (blockList > 0)
                Report.Line($"  block list of {blockList} domains");

            if (load.Clients > 0)
                Report.Line($"  {load.Clients} client subnet addresses, rate limit {QpmLimit} a minute");

            double idleCpu = ResourceSample.CpuPercent(idleStart, idleEnd);
            Report.Line($"  idle cpu {idleCpu:0.0}% of one core over {idle.TotalSeconds:0} s");
            Report.Line($"  idle rss {idleEnd.RssMiB:0.0} MiB, threads {idleEnd.Threads}");
            double loadCpu = ResourceSample.CpuPercent(sampling.Start, loadEnd);
            Report.Line($"  load cpu {loadCpu:0.0}% of one core");
            Report.Line($"  load rss end {loadEnd.RssMiB:0.0} MiB, max {sampling.MaxRssMiB:0.0} MiB");
            Report.Line($"  load threads max {sampling.MaxThreads}");
            Report.Line($"  upstream queries {upstream.TotalQueries - upstreamBefore}");
            if (entries is not null)
            {
                long end = await entries.ReadAsync(cancellationToken);
                Report.Line($"  cache entries end {end}, max sampled {entries.Max}, limit {cacheLimit}");
            }

            double toolSeconds = (loadEnd.Wall - sampling.Start.Wall).TotalSeconds;
            double toolCpuPercent = toolCpu.TotalSeconds / toolSeconds * 100;
            Report.Line($"tool: cpu {toolCpuPercent:0.0}% of one core during load");

            // Other processes share the cores, so a busy machine makes the server look slower.
            double machineCpu = MachineSample.CpuPercent(machineBefore, machineAfter);
            Report.Line($"other processes: cpu {machineCpu - loadCpu - toolCpuPercent:0.0}% of one core during load");
            return 0;
        }
        catch (OperationCanceledException)
        {
            return 130;
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    /// <summary>
    /// Signs in, waits, then has the server download its block lists again, and waits until the new download is
    /// read, which is when the lists' last download time changes.
    /// </summary>
    /// <returns>When the download was asked for and when it was read, as <see cref="Stopwatch"/> timestamps.</returns>
    private static async Task<(long Start, long End)> RefreshDuringLoadAsync(
        int webPort,
        string adminPassword,
        TimeSpan after,
        CancellationToken cancellationToken
    )
    {
        using ApiClient api = await ApiClient.SignInAsync(webPort, adminPassword, cancellationToken);
        DateTime? listedAt = await api.ListsUpdatedAtAsync(cancellationToken);

        await Task.Delay(after, cancellationToken);
        long start = Stopwatch.GetTimestamp();
        await api.UpdateListsAsync(cancellationToken);

        while (await api.ListsUpdatedAtAsync(cancellationToken) == listedAt)
        {
            if (Stopwatch.GetElapsedTime(start) > RefreshWait)
            {
                throw new TimeoutException(
                    $"The block list was not read again within {RefreshWait.TotalSeconds:0} s."
                );
            }

            await Task.Delay(100, cancellationToken);
        }

        return (start, Stopwatch.GetTimestamp());
    }

    /// <summary>The latency of the queries sent while the lists were downloaded and read, beside the rest.</summary>
    private static void ReportRefresh(LoadResult result, long loadStart, (long Start, long End) refresh)
    {
        double at = Stopwatch.GetElapsedTime(loadStart, refresh.Start).TotalSeconds;
        double took = Stopwatch.GetElapsedTime(refresh.Start, refresh.End).TotalSeconds;
        Report.Line($"refresh: asked {at:0.0} s into the load, read {took:0.0} s later");

        (string Label, bool Inside)[] windows = [("during", true), ("rest of load", false)];
        foreach ((string label, bool inside) in windows)
        {
            (double[] sorted, long lost) = result.Window(refresh.Start, refresh.End, inside);
            long sent = sorted.Length + lost;
            double p50 = LoadResult.Percentile(sorted, 0.50);
            double p99 = LoadResult.Percentile(sorted, 0.99);
            double max = LoadResult.Percentile(sorted, 1);
            Report.Line($"  {label}: {sent} sent, timed out {lost}, ms p50 {p50:0.00} p99 {p99:0.00} max {max:0.00}");
        }
    }

    /// <summary>The Release build output, found by walking up from the current directory to the repo root.</summary>
    private static string DefaultApp()
    {
        for (DirectoryInfo? dir = new(Environment.CurrentDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "DnsServer.sln")))
                return Path.Combine(dir.FullName, "DnsServerApp", "bin", "Release", "DnsServerApp.dll");
        }

        throw new ArgumentException("Run from inside the repo, or pass --app <path to DnsServerApp.dll>.");
    }

    /// <summary>A name the generated block list holds, outside the zone the load asks for.</summary>
    private static string BlockedName(int index) => $"ad{index}.block.example";

    /// <summary>
    /// Writes the config folder a run would use into <c>--folder</c> and keeps it, for a server started by hand with
    /// DNS on 127.0.0.1 at <c>--dns-port</c>, forwarding to 127.0.0.1 at <c>--upstream-port</c>.
    /// </summary>
    public static async Task<int> ConfigAsync(Options options)
    {
        string folder = Path.GetFullPath(options.Required("folder"));
        IPEndPoint dns = new(IPAddress.Loopback, options.Int("dns-port", 5353));
        IPEndPoint upstream = new(IPAddress.Loopback, options.Int("upstream-port", 5399));
        options.ThrowIfUnread();

        Directory.CreateDirectory(folder);
        await WriteConfigAsync(folder, dns, upstream, null, null, false);
        return 0;
    }

    /// <summary>
    /// Writes the config a first start would write, then points it at the fake upstream. DNSSEC
    /// validation is off because the fake upstream's answers are unsigned. Returns the resolutions per core
    /// the config holds, which is the server's default when <paramref name="perCore"/> is null, and the
    /// cache entry limit.
    /// </summary>
    /// <param name="blockListUrl">
    /// A block list for the server to import at its first start and download. None when null.
    /// </param>
    /// <param name="clientSubnets">
    /// Takes the client address from a query's client subnet option when it comes from loopback, and
    /// raises the IPv4 rate limits past any rate a run sends.
    /// </param>
    private static async Task<(ushort ResolutionsPerCore, long CacheLimit)> WriteConfigAsync(
        string folder,
        IPEndPoint dns,
        IPEndPoint upstream,
        ushort? perCore,
        string? blockListUrl,
        bool clientSubnets
    )
    {
        // The server imports these upstream files into porter.db at its first start.
        await using LogManager log = new(true, folder);
        log.ImportConfig(null);
        await using (FileStream logConfig = File.Create(Path.Combine(folder, "log.config")))
            log.WriteBackupTo(logConfig);

        string dohwww = Path.Combine(folder, "dohwww");
        Directory.CreateDirectory(dohwww);

        await using DnsServer server = new(folder, dohwww, [dns], log);
        server.ImportConfig(null);
        server.Forwarders = [new NameServerAddress(upstream, DnsTransportProtocol.Udp)];
        server.DnssecValidation = false;
        if (perCore is { } value)
            server.MaxConcurrentResolutionsPerCore = value;

        if (clientSubnets)
        {
            server.EnableEDnsClientSubnetSourceAddress = true;
            server.DnsReverseProxyNetworkACL = [NetworkAccessControl.Parse("127.0.0.0/8")];
            server.QpmPrefixLimitsIPv4 = new Dictionary<int, (int, int)>
            {
                [32] = (QpmLimit, QpmLimit),
                [24] = (QpmLimit, QpmLimit),
            };
        }

        if (blockListUrl is not null)
        {
            // Upstream's blocklist.config: "BL", version 1, the URL count, each URL as a length byte and UTF-8, the
            // update interval in hours, and the last update time.
            byte[] url = Encoding.UTF8.GetBytes(blockListUrl);
            await using BinaryWriter writer = new(File.Create(Path.Combine(folder, "blocklist.config")));
            writer.Write("BL"u8);
            writer.Write((byte)1);
            writer.Write((byte)1);
            writer.Write((byte)url.Length);
            writer.Write(url);
            writer.Write(24);
            writer.Write(0L);
        }

        await using (FileStream dnsConfig = File.Create(Path.Combine(folder, "dns.config")))
            server.WriteBackupTo(dnsConfig);

        return (server.MaxConcurrentResolutionsPerCore, server.CacheZoneManager.MaximumEntries);
    }

    /// <summary>Samples the server once a second from construction until <see cref="Stop"/>.</summary>
    private sealed class LoadSampling : IDisposable
    {
        private readonly ResourceSampler _sampler;
        private readonly bool _print;
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _loop;
        private long _maxRss;
        private int _maxThreads;

        public LoadSampling(ResourceSampler sampler, bool print)
        {
            _sampler = sampler;
            _print = print;
            Start = sampler.Read();
            Track(Start);

            if (print)
                Console.WriteLine("seconds,cpu_percent_of_one_core,rss_mib,threads");

            _loop = Task.Run(SampleAsync);
        }

        public ResourceSample Start { get; }

        public double MaxRssMiB => Interlocked.Read(ref _maxRss) / (1024.0 * 1024.0);

        public int MaxThreads => Volatile.Read(ref _maxThreads);

        public ResourceSample Stop()
        {
            ResourceSample end = _sampler.Read();
            _stop.Cancel();
            _loop.Wait();
            Track(end);
            return end;
        }

        public void Dispose() => _stop.Dispose();

        private async Task SampleAsync()
        {
            ResourceSample previous = Start;
            while (!_stop.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(1), _stop.Token);
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                ResourceSample current = _sampler.Read();
                Track(current);
                if (_print)
                    Report.SampleLine(previous, current);

                previous = current;
            }
        }

        private void Track(ResourceSample sample)
        {
            if (sample.RssBytes > Interlocked.Read(ref _maxRss))
                Interlocked.Exchange(ref _maxRss, sample.RssBytes);

            if (sample.Threads > Volatile.Read(ref _maxThreads))
                Volatile.Write(ref _maxThreads, sample.Threads);
        }
    }
}
