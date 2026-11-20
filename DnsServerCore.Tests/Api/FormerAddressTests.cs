using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Threading.Tasks;
using DnsServerCore.Tests.Auth;
using DnsServerCore.Tests.Blocking;
using DnsServerCore.Tests.EndToEnd;
using Xunit;

namespace DnsServerCore.Tests.Api;

/// <summary>
/// After the console's port changes, it keeps answering at the old one for a while, so a browser there can follow.
/// The window is two minutes in production and seconds here.
/// </summary>
public sealed class FormerAddressTests
{
    // Long enough for a loaded machine to see the old port answer, short enough to watch it close.
    private static readonly TimeSpan Window = TimeSpan.FromSeconds(20);

    private static readonly TimeSpan RestartTimeout = TimeSpan.FromSeconds(60);

    /// <summary>Moves the console to a port. False means the server refused the port before trying it.</summary>
    private delegate Task<bool> Mover(WebServiceHarness web, int port);

    [Fact]
    public async Task TheOldPort_AnswersThroughTheWindow_ThenCloses()
    {
        await AssertMoveKeepsTheOldPortAsync(
            static async (web, port) =>
            {
                (await web.CallAsync(
                    "/api/settings/set",
                    await web.AdminTokenAsync(),
                    ("webServiceHttpPort", port.ToString(CultureInfo.InvariantCulture))
                )).EnsureOk();
                return true;
            }
        );
    }

    [Fact]
    public async Task AMoveThroughTheConsoleSettings_KeepsTheOldPortThroughTheWindow()
    {
        await AssertMoveKeepsTheOldPortAsync(
            static async (web, port) =>
            {
                Dictionary<string, object?> body =
                    SettingsCalls.Editable(await SettingsCalls.GetAsync(web, "console"));
                body["httpPort"] = port;

                V1Reply reply = await SettingsCalls.PutAsync(web, "console", body);
                if (reply.Status == HttpStatusCode.Conflict)
                    return false;

                reply.Expect(HttpStatusCode.OK);
                Assert.Equal(port, reply.Json.GetProperty("httpPort").GetInt32());
                return true;
            }
        );
    }

    private static async Task AssertMoveKeepsTheOldPortAsync(Mover move)
    {
        await using WebServiceHarness web = await WebServiceHarness.StartAsync();
        web.WebService.FormerAddressWindow = Window;
        int oldPort = web.BaseAddress.Port;
        int newPort = await MoveAsync(web, move);

        Assert.True(web.WebService.IsWebServicePort(oldPort), "The console kept no listener at the old port.");
        Assert.True(await AnswersAsync(oldPort), "The old port didn't answer inside the window.");
        Assert.Equal(newPort, web.WebService.WebServiceHttpPort);

        await DnsRequest.WaitUntilAsync(
            async () => !web.WebService.IsWebServicePort(oldPort) && !await AnswersAsync(oldPort),
            "the old port to close",
            Window + TimeSpan.FromSeconds(30)
        );
        Assert.True(await AnswersAsync(newPort));
    }

    /// <summary>
    /// Moves the console to a free port and waits for the restart that follows, which also starts the listener at
    /// the old port. Another test can take the port between the check and the bind, and then the server refuses it or
    /// goes back to the old one, so a few ports are tried.
    /// </summary>
    /// <returns>The new port.</returns>
    private static async Task<int> MoveAsync(WebServiceHarness web, Mover move)
    {
        for (int attempt = 1; ; attempt++)
        {
            int newPort = LoopbackPorts.Free();
            bool moved = false;

            if (await move(web, newPort))
            {
                await web.WebService.LastRestart.WaitAsync(RestartTimeout, TestContext.Current.CancellationToken);
                moved = (web.WebService.WebServiceHttpPort == newPort) && await AnswersAsync(newPort);
            }

            if (moved || (attempt == 3))
            {
                Assert.True(moved, "The console never bound a new port.");
                return newPort;
            }
        }
    }

    /// <summary>Whether the console answers its login page's first call on this loopback port.</summary>
    /// <remarks>
    /// A listener closing while it is asked resets the connection, which SocketsHttpHandler can throw as a bare
    /// SocketException instead of an HttpRequestException, and an overloaded one can miss the client's timeout. Each
    /// means the port didn't answer.
    /// </remarks>
    private static async Task<bool> AnswersAsync(int port)
    {
        using HttpClient client = new() { Timeout = TimeSpan.FromSeconds(5) };

        try
        {
            using HttpResponseMessage response = await client.GetAsync(
                "http://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/api/v1/auth/methods",
                TestContext.Current.CancellationToken
            );
            return response.StatusCode == HttpStatusCode.OK;
        }
        catch (Exception ex) when (ex is HttpRequestException or SocketException
            || ((ex is TaskCanceledException) && !TestContext.Current.CancellationToken.IsCancellationRequested))
        {
            return false;
        }
    }
}
