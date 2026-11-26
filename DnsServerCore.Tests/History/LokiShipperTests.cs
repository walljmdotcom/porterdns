using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using DnsServerCore.Api;
using DnsServerCore.History;
using DnsServerCore.Tests.Api;
using DnsServerCore.Tests.Auth;
using DnsServerCore.Tests.Blocking;
using DnsServerCore.Tests.Devices;
using Xunit;

namespace DnsServerCore.Tests.History;

/// <summary>A Loki that takes every push, or refuses them with a status, and remembers what it was sent.</summary>
internal sealed class FakeLoki : HttpMessageHandler
{
    private readonly Lock _gate = new();
    private readonly List<(string Url, string Body, string? ContentType)> _pushes = [];

    /// <summary>What the next pushes are answered with.</summary>
    public HttpStatusCode Status { get; set; } = HttpStatusCode.NoContent;

    public IReadOnlyList<(string Url, string Body, string? ContentType)> Pushes
    {
        get
        {
            lock (_gate)
                return [.. _pushes];
        }
    }

    /// <summary>Every line pushed so far, in order.</summary>
    public List<string> Lines() =>
        [
            .. Pushes.SelectMany(
                static push =>
                {
                    using JsonDocument body = JsonDocument.Parse(push.Body);
                    return body.RootElement.GetProperty("streams")[0].GetProperty("values").EnumerateArray()
                        .Select(static value => value[1].GetString() ?? "")
                        .ToList();
                }
            ),
        ];

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken
    )
    {
        string body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
        HttpStatusCode status = Status;
        if (status == HttpStatusCode.NoContent)
        {
            string url = request.RequestUri?.AbsoluteUri ?? "";
            lock (_gate)
                _pushes.Add((url, body, request.Content?.Headers.ContentType?.MediaType));
        }

        return new HttpResponseMessage(status);
    }
}

/// <summary>
/// Shipping the server log to Loki: what a push holds, lines kept and sent again while Loki is down, the oldest
/// dropped past the limit, and nothing held while no address is set.
/// </summary>
public sealed class LokiShipperTests
{
    private const string Url = "https://loki.example/loki/api/v1/push";

    private static readonly DateTime At = new(2026, 3, 1, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public async Task WaitingLines_GoOutTogether_UnderTheJobAndHostLabels()
    {
        await using Rig rig = new();
        rig.Shipper.Add(At, "first line");
        rig.Shipper.Add(At.AddMilliseconds(1.5), "second \"quoted\" line");

        Assert.True(await rig.Shipper.SendAsync(TestContext.Current.CancellationToken));

        (string url, string body, string? contentType) = Assert.Single(rig.Loki.Pushes);
        Assert.Equal(Url, url);
        Assert.Equal("application/json", contentType);
        using JsonDocument json = JsonDocument.Parse(body);
        JsonElement stream = Assert.Single(json.RootElement.GetProperty("streams").EnumerateArray());
        Assert.Equal("porterdns", stream.GetProperty("stream").GetProperty("job").GetString());
        Assert.Equal("porter.test", stream.GetProperty("stream").GetProperty("host").GetString());
        JsonElement[] values = [.. stream.GetProperty("values").EnumerateArray()];
        Assert.Equal("1772366400000000000", values[0][0].GetString());
        Assert.Equal("first line", values[0][1].GetString());
        Assert.Equal("1772366400001500000", values[1][0].GetString());
        Assert.Equal("second \"quoted\" line", values[1][1].GetString());

        Assert.Equal(0, rig.Shipper.Waiting);
        Assert.True(await rig.Shipper.SendAsync(TestContext.Current.CancellationToken));
        Assert.Single(rig.Loki.Pushes);
    }

    [Fact]
    public async Task WhileLokiIsDown_LinesAreKeptAndSentAgain_AndTheLogSaysSoOnce()
    {
        await using Rig rig = new();
        rig.Loki.Status = HttpStatusCode.ServiceUnavailable;
        rig.Shipper.Add(At, "kept one");

        Assert.False(await rig.Shipper.SendAsync(TestContext.Current.CancellationToken));
        rig.Shipper.Add(At, "kept two");
        Assert.False(await rig.Shipper.SendAsync(TestContext.Current.CancellationToken));
        Assert.Equal(2, rig.Shipper.Waiting);

        rig.Loki.Status = HttpStatusCode.NoContent;
        Assert.True(await rig.Shipper.SendAsync(TestContext.Current.CancellationToken));

        Assert.Equal(["kept one", "kept two"], rig.Loki.Lines());
        Assert.Equal(0, rig.Shipper.Waiting);

        string[] logged = await rig.LoggedAsync();
        Assert.Single(logged, static line => line.Contains("could not be sent to Loki", StringComparison.Ordinal));
        Assert.Contains(logged, static line => line.Contains("503", StringComparison.Ordinal));
        Assert.Single(logged, static line => line.Contains("reaches Loki again", StringComparison.Ordinal));
    }

    [Fact]
    public async Task PastTheLimit_TheOldestLinesAreDropped_AndABatchHoldsAThousand()
    {
        await using Rig rig = new();
        rig.Loki.Status = HttpStatusCode.BadGateway;
        Assert.False(await SendOneAsync(rig, "the failure that starts the count"));

        for (int i = 0; i < LokiShipper.MaxWaiting + 5; i++)
            rig.Shipper.Add(At, "line " + i);

        Assert.Equal(LokiShipper.MaxWaiting, rig.Shipper.Waiting);

        rig.Loki.Status = HttpStatusCode.NoContent;
        Assert.True(await rig.Shipper.SendAsync(TestContext.Current.CancellationToken));

        Assert.Equal(LokiShipper.MaxWaiting / LokiShipper.MaxBatch, rig.Loki.Pushes.Count);
        List<string> lines = rig.Loki.Lines();
        Assert.Equal(LokiShipper.MaxWaiting, lines.Count);
        Assert.Equal("line 5", lines[0]);
        Assert.Equal("line " + (LokiShipper.MaxWaiting + 4), lines[^1]);
        Assert.Contains(
            await rig.LoggedAsync(),
            static line => line.Contains("6 lines were dropped", StringComparison.Ordinal)
        );
    }

    [Fact]
    public async Task WithNoAddress_NothingIsHeld_AndClearingItDropsWhatWaits()
    {
        await using Rig rig = new();
        rig.Url = "";
        rig.Shipper.Add(At, "nowhere to go");
        Assert.Equal(0, rig.Shipper.Waiting);

        rig.Url = Url;
        rig.Shipper.Add(At, "waiting");
        rig.Url = "";
        Assert.True(await rig.Shipper.SendAsync(TestContext.Current.CancellationToken));

        Assert.Equal(0, rig.Shipper.Waiting);
        Assert.Empty(rig.Loki.Pushes);
    }

    /// <summary>
    /// A running server ships what its log writes once the address is set, and nothing before. The address is the
    /// logging settings' own.
    /// </summary>
    [Fact]
    public async Task ARunningServer_ShipsItsLog_OnceTheSettingsNameLoki()
    {
        using FakeLoki loki = new();
        await using WebServiceHarness web = await WebServiceHarness.StartAsync(lokiHttp: () => loki);
        LokiShipper shipper = web.WebService.Loki ?? throw new InvalidOperationException("No shipper.");

        // The harness's server writes no log, and only what the log writes is shipped.
        LogManager log = ((IApiHost)web.WebService).Log;
        log.LogFolder = "logs";
        log.LoggingType = LoggingType.File;
        Assert.Equal(0, shipper.Waiting);

        JsonElement settings = await SettingsCalls.GetAsync(web, "logging");
        var body = new
        {
            queryHistory = settings.GetProperty("queryHistory"),
            statsRetentionDays = settings.GetProperty("statsRetentionDays"),
            serverLog = settings.GetProperty("serverLog"),
            loki = new { url = Url },
        };
        (await SettingsCalls.PutAsync(web, "logging", body)).Expect(HttpStatusCode.OK);

        // The change's own log line is written after the address is set, on the log's task.
        await DnsRequest.WaitUntilAsync(() => shipper.Waiting > 0, "the log line to reach the shipper");
        Assert.True(await shipper.SendAsync(TestContext.Current.CancellationToken));

        Assert.Equal(Url, loki.Pushes[0].Url);
        Assert.Contains(
            loki.Lines(),
            static line => line.Contains("[admin] Logging settings were updated.", StringComparison.Ordinal)
        );
    }

    private static async Task<bool> SendOneAsync(Rig rig, string line)
    {
        rig.Shipper.Add(At, line);
        return await rig.Shipper.SendAsync(TestContext.Current.CancellationToken);
    }

    /// <summary>A shipper with a fake Loki, a log of its own, and timers that never fire.</summary>
    private sealed class Rig : IAsyncDisposable
    {
        private readonly ConfigFolder _folder = new();
        private readonly LogManager _log;

        public Rig()
        {
            _log = new LogManager(false, _folder.Path);
            _log.LoadSettings(_log.CaptureSettings() with { LoggingType = (long)LoggingType.File, Folder = "logs" });
            Shipper = new LokiShipper(() => Url, static () => "porter.test", Loki, _log, new ManualTime(At));
        }

        public string Url { get; set; } = LokiShipperTests.Url;

        public FakeLoki Loki { get; } = new();

        public LokiShipper Shipper { get; }

        /// <summary>The lines the shipper's own log has written.</summary>
        public async Task<string[]> LoggedAsync()
        {
            string file = _log.CurrentLogFile;
            await _log.DisposeAsync();
            return await System.IO.File.ReadAllLinesAsync(file, TestContext.Current.CancellationToken);
        }

        public async ValueTask DisposeAsync()
        {
            await Shipper.DisposeAsync();
            await _log.DisposeAsync();
            _folder.Dispose();
        }
    }
}
