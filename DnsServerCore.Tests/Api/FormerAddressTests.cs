using System;
using System.Globalization;
using System.Net;
using System.Net.Http;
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

    [Fact]
    public async Task TheOldPort_AnswersThroughTheWindow_ThenCloses()
    {
        await using WebServiceHarness web = await WebServiceHarness.StartAsync();
        web.WebService.FormerAddressWindow = Window;
        int oldPort = web.BaseAddress.Port;
        int newPort = await MoveAsync(web);

        await DnsRequest.WaitUntilAsync(() => AnswersAsync(oldPort), "the old port to answer after the move", Window);
        Assert.Equal(newPort, web.WebService.WebServiceHttpPort);

        await DnsRequest.WaitUntilAsync(
            async () => !await AnswersAsync(oldPort),
            "the old port to close",
            Window + TimeSpan.FromSeconds(30)
        );
        Assert.True(await AnswersAsync(newPort));
    }

    /// <summary>
    /// Moves the console to a free port and waits until it answers there. Another test can take the port between the
    /// check and the bind, and then the server goes back to the old one, so a few ports are tried.
    /// </summary>
    /// <returns>The new port.</returns>
    private static async Task<int> MoveAsync(WebServiceHarness web)
    {
        for (int attempt = 1; ; attempt++)
        {
            int newPort = LoopbackPorts.Free();

            (await web.CallAsync(
                "/api/settings/set",
                await web.AdminTokenAsync(),
                ("webServiceHttpPort", newPort.ToString(CultureInfo.InvariantCulture))
            )).EnsureOk();

            bool answered = false;
            await DnsRequest.WaitUntilAsync(
                async () => (answered = await AnswersAsync(newPort)) || (web.WebService.WebServiceHttpPort != newPort),
                "the new port to answer, or the server to go back to the old one",
                TimeSpan.FromSeconds(60)
            );

            if (answered || (attempt == 3))
            {
                Assert.True(answered, "The console never bound a new port.");
                return newPort;
            }
        }
    }

    /// <summary>Whether the console answers its login page's first call on this loopback port.</summary>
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
        catch (HttpRequestException)
        {
            return false;
        }
    }
}
