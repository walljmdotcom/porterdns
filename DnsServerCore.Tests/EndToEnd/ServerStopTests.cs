using System;
using System.IO;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using DnsServerCore.Tests.Blocking;
using TechnitiumLibrary.Net.Dns;
using Xunit;

namespace DnsServerCore.Tests.EndToEnd;

/// <summary>
/// A stopped server answers nothing. DNS clients pool TCP connections by server address, so a connection left
/// open by a stopped server would answer for whatever server next listens on that address.
/// </summary>
public sealed class ServerStopTests
{
    [Fact]
    public async Task AStoppedServer_ClosesTheConnectionsItAccepted_InsteadOfAnswering()
    {
        await using LoopbackServer server = await LoopbackServer.StartAsync();
        server.AddZone("stop.test", "www.stop.test", "192.0.2.1");

        using TcpClient tcp = new();
        await tcp.ConnectAsync(server.EndPoints[0], TestContext.Current.CancellationToken);
        NetworkStream stream = tcp.GetStream();

        DnsDatagram answered = await AskAsync(stream, TimeSpan.FromSeconds(10));
        Assert.Equal(DnsResponseCode.NoError, answered.RCODE);

        await server.Server.StopAsync();

        await Assert.ThrowsAnyAsync<IOException>(() => AskAsync(stream, TimeSpan.FromSeconds(5)));
    }

    private static async Task<DnsDatagram> AskAsync(NetworkStream stream, TimeSpan timeout)
    {
        using CancellationTokenSource wait = CancellationTokenSource.CreateLinkedTokenSource(
            TestContext.Current.CancellationToken
        );
        wait.CancelAfter(timeout);

        await DnsRequest.For("www.stop.test").WriteToTcpAsync(stream, cancellationToken: wait.Token);
        return await DnsDatagram.ReadFromTcpAsync(stream, cancellationToken: wait.Token);
    }
}
