using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using DnsServerCore.Tests.EndToEnd;

namespace DnsPerf;

internal static class Program
{
    private const string Usage = """
        Usage: DnsPerf <command> [options]

          run       Start DnsServerApp on loopback against a fake upstream, load it, and print a summary.
                    --qps 1000 --duration 30 --hit-ratio 0.1 --hot-names 100 --resolutions-per-core <default>
                    --upstream-delay 0 --idle 10 --timeout 2 --sockets 4 --app <DnsServerApp.dll> --samples
                    --cache-entries --block-list 0 --clients 0
          load      Send queries to a running server and print latency and timeouts.
                    --server 127.0.0.1:5353 --qps 1000 --duration 30 --hit-ratio 0.1 --hot-names 100
                    --timeout 2 --sockets 4 --clients 0
          upstream  Answer every A query with 198.51.100.1 until Ctrl+C.
                    --port 0 --ttl 300
          monitor   Print CPU, RSS, and threads of a process once per interval as CSV.
                    --pid <pid> --interval 1 --duration 0 (0 runs until the process exits or Ctrl+C)
        """;

    public static async Task<int> Main(string[] args)
    {
        if (args.Length == 0)
        {
            await Console.Error.WriteLineAsync(Usage);
            return 2;
        }

        using CancellationTokenSource cancel = new();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cancel.Cancel();
        };

        try
        {
            Options options = new(args.AsSpan(1));
            return args[0] switch
            {
                "run" => await ServerRun.RunAsync(options, cancel.Token),
                "config" => await ServerRun.ConfigAsync(options),
                "load" => Load(options, cancel.Token),
                "upstream" => await UpstreamAsync(options, cancel.Token),
                "monitor" => await MonitorAsync(options, cancel.Token),
                _ => throw new ArgumentException($"Unknown command '{args[0]}'."),
            };
        }
        catch (ArgumentException ex)
        {
            await Console.Error.WriteLineAsync(ex.Message);
            await Console.Error.WriteLineAsync(Usage);
            return 2;
        }
    }

    internal static LoadOptions LoadOptionsFrom(Options options, System.Net.IPEndPoint server) => new(
        server,
        options.Int("qps", 1000),
        options.Seconds("duration", 30),
        options.Double("hit-ratio", 0.1),
        options.Int("hot-names", 100),
        options.Seconds("timeout", 2),
        options.Int("sockets", 4),
        options.Int("clients", 0)
    );

    private static int Load(Options options, CancellationToken cancellationToken)
    {
        LoadOptions load = LoadOptionsFrom(options, options.EndPoint("server"));
        options.ThrowIfUnread();

        int warmed = LoadGenerator.Warm(load.Server, load.HotNames, load.Timeout);
        Console.WriteLine($"warmed {warmed} of {load.HotNames} hot names");

        LoadResult result = LoadGenerator.Run(load, null, cancellationToken);
        Report.Load(load, result);
        return 0;
    }

    private static async Task<int> UpstreamAsync(Options options, CancellationToken cancellationToken)
    {
        int port = options.Int("port", 0);
        uint ttl = (uint)options.Int("ttl", 300);
        options.ThrowIfUnread();

        await using FakeUpstream upstream = new(port);
        upstream.AnswerEveryName("198.51.100.1", ttl);
        Console.WriteLine($"fake upstream on {upstream.EndPoint}, Ctrl+C to stop");

        try
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
        }
        catch (OperationCanceledException)
        {
        }

        Console.WriteLine($"answered {upstream.TotalQueries} queries");
        return 0;
    }

    private static async Task<int> MonitorAsync(Options options, CancellationToken cancellationToken)
    {
        int pid = int.Parse(options.Required("pid"), CultureInfo.InvariantCulture);
        TimeSpan interval = options.Seconds("interval", 1);
        TimeSpan duration = options.Seconds("duration", 0);
        options.ThrowIfUnread();

        using ResourceSampler sampler = new(pid);
        Console.WriteLine("seconds,cpu_percent_of_one_core,rss_mib,threads");

        ResourceSample previous = sampler.Read();
        try
        {
            while (!sampler.HasExited && (duration == TimeSpan.Zero || previous.Wall < duration))
            {
                await Task.Delay(interval, cancellationToken);
                ResourceSample current = sampler.Read();
                Report.SampleLine(previous, current);
                previous = current;
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or System.IO.IOException)
        {
            // Ctrl+C, or the process exited between the check and the read.
        }

        return 0;
    }
}
