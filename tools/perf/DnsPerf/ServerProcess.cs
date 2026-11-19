using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;

namespace DnsPerf;

/// <summary>DnsServerApp running as a child process. Disposing kills it.</summary>
internal sealed class ServerProcess : IDisposable
{
    private const string StartedLine = "was started successfully";
    private const string StoppingLine = "is stopping";

    private static readonly TimeSpan StartTimeout = TimeSpan.FromSeconds(120);

    private readonly Process _process;
    private readonly ConcurrentQueue<string> _output = new();
    private readonly TaskCompletionSource<bool> _started = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private ServerProcess(Process process)
    {
        _process = process;
        _process.OutputDataReceived += OnOutput;
        _process.ErrorDataReceived += OnOutput;
        _process.Exited += (_, _) => _started.TrySetResult(false);
    }

    public int Id => _process.Id;

    public string Output => string.Join(Environment.NewLine, _output);

    /// <summary>
    /// Runs the app with the web console on 127.0.0.1 at <paramref name="webPort"/> and logs inside
    /// the config folder, and waits for it to report that it started. The config folder must be new, since
    /// the server only sets the admin password when it creates its users.
    /// </summary>
    public static async Task<ServerProcess> StartAsync(
        string app,
        string configFolder,
        int webPort,
        string adminPassword,
        CancellationToken cancellationToken
    )
    {
        ProcessStartInfo start = new("dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        start.ArgumentList.Add(app);
        start.ArgumentList.Add(configFolder);
        start.ArgumentList.Add("--portable-app");
        start.ArgumentList.Add("--stop-if-bind-fails");
        start.Environment["DNS_SERVER_WEB_SERVICE_LOCAL_ADDRESSES"] = "127.0.0.1";
        start.Environment["DNS_SERVER_WEB_SERVICE_HTTP_PORT"] = webPort.ToString(CultureInfo.InvariantCulture);
        start.Environment["DNS_SERVER_ADMIN_PASSWORD"] = adminPassword;

        Process process = new() { StartInfo = start, EnableRaisingEvents = true };
        ServerProcess server = new(process);
        try
        {
            process.Start();
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            bool started = await server._started.Task.WaitAsync(StartTimeout, cancellationToken);
            if (!started)
                throw new InvalidOperationException("DnsServerApp did not start. Its output:\n" + server.Output);

            return server;
        }
        catch
        {
            server.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        try
        {
            if (!_process.HasExited)
            {
                _process.Kill(entireProcessTree: true);
                _process.WaitForExit();
            }
        }
        catch (InvalidOperationException)
        {
            // Never started.
        }

        _process.Dispose();
    }

    private void OnOutput(object sender, DataReceivedEventArgs e)
    {
        if (e.Data is not { } line)
            return;

        _output.Enqueue(line);
        if (line.Contains(StartedLine, StringComparison.Ordinal))
            _started.TrySetResult(true);
        else if (line.Contains(StoppingLine, StringComparison.Ordinal))
            _started.TrySetResult(false);
    }
}
