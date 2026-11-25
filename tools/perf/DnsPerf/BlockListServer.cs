using System;
using System.Collections.Generic;
using System.Net;
using System.Text;
using System.Threading.Tasks;
using DnsServerCore.Tests.EndToEnd;

namespace DnsPerf;

/// <summary>
/// Serves one generated block list on loopback, since the server downloads lists only over http or https.
/// </summary>
internal sealed class BlockListServer : IDisposable
{
    private readonly HttpListener _listener = new();
    private readonly byte[] _body;
    private readonly Task _loop;

    public BlockListServer(IEnumerable<string> names)
    {
        int port = LoopbackPorts.Free();
        Url = $"http://127.0.0.1:{port}/block-list.txt";
        _body = Encoding.UTF8.GetBytes(string.Join('\n', names) + "\n");
        _listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        _listener.Start();
        _loop = ServeAsync();
    }

    public string Url { get; }

    private async Task ServeAsync()
    {
        while (true)
        {
            HttpListenerContext context;
            try
            {
                context = await _listener.GetContextAsync();
            }
            catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException)
            {
                return;
            }

            context.Response.ContentType = "text/plain";
            context.Response.ContentLength64 = _body.Length;
            await context.Response.OutputStream.WriteAsync(_body);
            context.Response.Close();
        }
    }

    public void Dispose()
    {
        _listener.Close();
        _loop.Wait();
    }
}
