using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using DnsServerCore.Data;
using DnsServerCore.Devices;
using Microsoft.Data.Sqlite;
using Xunit;

namespace DnsServerCore.Tests.Devices;

/// <summary>
/// Downloading the registries: only the fixed IEEE addresses, every check before the table is replaced, the old
/// table kept on any failure, and the schedule.
/// </summary>
public sealed class VendorRegistryTests
{
    private static readonly MacAddress NewMakerMac = VendorTableTests.Mac("3C:24:F0:00:00:01");

    [Fact]
    public async Task AGoodDownload_ReplacesTheTable_IsStored_AndAsksOnlyTheFixedAddresses()
    {
        await using Rig rig = await Rig.OpenAsync(Registries.Valid());
        FakeIeee ieee = FakeIeee.Serving(Registries.Valid((VendorBlock.MaL, "MA-L,3C24F0,New Maker,Somewhere")));
        rig.Ieee = ieee;
        Assert.Null((await rig.Registry.GetTableAsync())?.Find(NewMakerMac));

        await rig.Registry.RefreshAsync();

        Assert.Equal("New Maker", (await rig.Registry.GetTableAsync())?.Find(NewMakerMac)?.Name);
        Assert.Equal(
            Enum.GetValues<VendorBlock>().Select(VendorBlocks.Address),
            ieee.Requested
        );
        Assert.All(
            ieee.Requested,
            static uri => Assert.Equal("https://standards-oui.ieee.org", uri.GetLeftPart(UriPartial.Authority))
        );

        VendorRegistryStatus status = await rig.Registry.GetStatusAsync();
        Assert.Null(status.LastError);
        Assert.Equal(rig.Time.UtcNow, status.RefreshedAt);
        Assert.Equal(rig.Time.UtcNow.AddDays(30), status.NextRefreshAt);
        Assert.Equal((true, "The vendor registry was updated, with 13,101 rows."), Assert.Single(rig.Refreshes));

        Assert.Equal(
            Enum.GetValues<VendorBlock>().Select(VendorBlocks.RegistryName).Order(StringComparer.Ordinal),
            await rig.StoredRegistriesAsync()
        );

        VendorRegistry reopened = await rig.ReopenAsync();
        Assert.Equal("New Maker", (await reopened.GetTableAsync())?.Find(NewMakerMac)?.Name);
    }

    [Fact]
    public async Task AnUnchangedDownload_ChangesNothingButTheRefreshTime()
    {
        await using Rig rig = await Rig.OpenAsync(Registries.Valid());
        rig.Ieee = FakeIeee.Serving(Registries.Valid());
        string? version = (await rig.Registry.GetTableAsync())?.Version;

        await rig.Registry.RefreshAsync();

        Assert.Equal(version, (await rig.Registry.GetTableAsync())?.Version);
        Assert.Empty(await rig.StoredRegistriesAsync());
        Assert.Equal(rig.Time.UtcNow, (await rig.Registry.GetStatusAsync()).RefreshedAt);
        Assert.Equal((true, "The vendor registry is already up to date."), Assert.Single(rig.Refreshes));
    }

    public static TheoryData<string, Failure, string> Failures =>
        new()
        {
            { "not found", Failure.NotFound, "IEEE answered 404 for oui.csv." },
            { "server error on one file", Failure.ServerErrorOnMam, "IEEE answered 503 for mam.csv." },
            {
                "redirect elsewhere",
                Failure.Redirect,
                "IEEE redirected the request for oui.csv, and Porter follows no redirects."
            },
            {
                "redirect already followed",
                Failure.AnsweredFromElsewhere,
                "The answer for oui.csv came from another address."
            },
            { "declared too large", Failure.DeclaredTooLarge, "oui.csv is larger than 32 MiB." },
            { "streams too much", Failure.StreamsTooMuch, "oui.csv is larger than 32 MiB." },
            { "HTML error page", Failure.HtmlPage, "oui.csv: The file is an HTML or JSON page, not the registry." },
            { "JSON error page", Failure.JsonPage, "iab.csv: The file is an HTML or JSON page, not the registry." },
            { "cut short", Failure.Truncated, "oui.csv: The file ends partway through line 10001." },
            { "wrong header", Failure.WrongHeader, "oui36.csv: The first line isn't the registry's header." },
            { "short row", Failure.ShortRow, "cid.csv: Line 2 has 2 fields, and a row needs at least three." },
            { "bad prefix", Failure.BadPrefix, "mam.csv: Line 2's assignment '3C24F0' isn't 7 hex digits." },
            { "too few rows", Failure.TooFewRows, "cid.csv has 99 rows, fewer than the 100 the registry should hold." },
            { "network down", Failure.Unreachable, "Porter couldn't reach IEEE." },
            {
                "shrinks over 10%",
                Failure.Shrinks,
                "The download has 13,100 rows, more than 10% fewer than the 15,100 in use."
            },
        };

    [Theory]
    [MemberData(nameof(Failures))]
    public async Task AFailedDownload_KeepsTheTableInUse_AndSaysWhy(string because, Failure failure, string error)
    {
        Dictionary<VendorBlock, byte[]> snapshot = Registries.Valid();
        if (failure == Failure.Shrinks)
            snapshot[VendorBlock.MaL] = Filler(VendorBlock.MaL, 12_000);

        await using Rig rig = await Rig.OpenAsync(snapshot);
        rig.Ieee = Answer(failure);
        string? version = (await rig.Registry.GetTableAsync())?.Version;

        await rig.Registry.RefreshAsync();

        Assert.Equal(version, (await rig.Registry.GetTableAsync())?.Version);
        VendorRegistryStatus status = await rig.Registry.GetStatusAsync();
        Assert.True(error == status.LastError, because + ": " + status.LastError);
        Assert.NotEqual(rig.Time.UtcNow, status.RefreshedAt);
        Assert.Empty(await rig.StoredRegistriesAsync());
        (bool succeeded, string message) = Assert.Single(rig.Refreshes);
        Assert.False(succeeded);
        Assert.EndsWith(error, message, StringComparison.Ordinal);

        VendorRegistry reopened = await rig.ReopenAsync();
        Assert.Equal(error, (await reopened.GetStatusAsync()).LastError);
        Assert.Equal(version, (await reopened.GetTableAsync())?.Version);
    }

    [Fact]
    public async Task ADownloadUnder10PercentSmaller_IsTaken()
    {
        Dictionary<VendorBlock, byte[]> snapshot = Registries.Valid();
        snapshot[VendorBlock.MaL] = Filler(VendorBlock.MaL, 11_000);
        await using Rig rig = await Rig.OpenAsync(snapshot);
        rig.Ieee = FakeIeee.Serving(Registries.Valid());

        await rig.Registry.RefreshAsync();

        Assert.Equal(13_100, (await rig.Registry.GetTableAsync())?.Total);
        Assert.Null((await rig.Registry.GetStatusAsync()).LastError);
    }

    [Fact]
    public async Task Failures_BackOffFromAnHour_UpToTheInterval_AndASuccessGoesBackToTheInterval()
    {
        await using Rig rig = await Rig.OpenAsync(Registries.Valid());
        rig.Ieee = Answer(Failure.Unreachable);
        rig.Time.Advance(TimeSpan.FromHours(1));

        await rig.Registry.RefreshAsync();
        Assert.Equal(rig.Time.UtcNow.AddHours(1), (await rig.Registry.GetStatusAsync()).NextRefreshAt);

        await rig.Registry.RefreshAsync();
        Assert.Equal(rig.Time.UtcNow.AddHours(2), (await rig.Registry.GetStatusAsync()).NextRefreshAt);

        await rig.Registry.SetRefreshIntervalAsync(1, CancellationToken.None);
        for (int i = 0; i < 6; i++)
            await rig.Registry.RefreshAsync();

        Assert.Equal(rig.Time.UtcNow.AddDays(1), (await rig.Registry.GetStatusAsync()).NextRefreshAt);

        rig.Ieee = FakeIeee.Serving(Registries.Valid());
        await rig.Registry.RefreshAsync();
        Assert.Equal(rig.Time.UtcNow.AddDays(1), (await rig.Registry.GetStatusAsync()).NextRefreshAt);
    }

    [Fact]
    public async Task TheFirstRefresh_WaitsFiveMinutesAfterStart_EvenWhenOverdue()
    {
        await using Rig rig = await Rig.OpenAsync(Registries.Valid(), snapshotAge: TimeSpan.FromDays(400));

        VendorRegistryStatus status = await rig.Registry.GetStatusAsync();

        Assert.Equal(rig.StartedAt + VendorRegistry.FirstCheckDelay, status.NextRefreshAt);
        Assert.Equal(rig.StartedAt - TimeSpan.FromDays(400), status.RefreshedAt);
    }

    [Fact]
    public async Task TheRefreshInterval_IsKeptAcrossARestart()
    {
        await using Rig rig = await Rig.OpenAsync(Registries.Valid(), snapshotAge: TimeSpan.FromDays(1));

        await rig.Registry.SetRefreshIntervalAsync(7, CancellationToken.None);
        Assert.Equal(rig.StartedAt + TimeSpan.FromDays(6), (await rig.Registry.GetStatusAsync()).NextRefreshAt);

        VendorRegistry reopened = await rig.ReopenAsync();
        Assert.Equal(7, (await reopened.GetStatusAsync()).RefreshIntervalDays);
    }

    [Fact]
    public async Task ARestart_KeepsTheLastErrorAndTheBackoff()
    {
        await using Rig rig = await Rig.OpenAsync(Registries.Valid());
        rig.Ieee = Answer(Failure.Unreachable);
        rig.Time.Advance(TimeSpan.FromHours(1));
        await rig.Registry.RefreshAsync();
        await rig.Registry.RefreshAsync();
        VendorRegistryStatus before = await rig.Registry.GetStatusAsync();
        Assert.Equal(rig.Time.UtcNow.AddHours(2), before.NextRefreshAt);

        VendorRegistry reopened = await rig.ReopenAsync();

        VendorRegistryStatus after = await reopened.GetStatusAsync();
        Assert.Equal(before.NextRefreshAt, after.NextRefreshAt);
        Assert.Equal(before.RefreshedAt, after.RefreshedAt);
        Assert.Equal("Porter couldn't reach IEEE.", after.LastError);

        await reopened.RefreshAsync();
        Assert.Equal(rig.Time.UtcNow.AddHours(4), (await reopened.GetStatusAsync()).NextRefreshAt);
    }

    [Fact]
    public async Task ASnapshotNewerThanTheStoredDownload_IsUsedInstead()
    {
        await using Rig rig = await Rig.OpenAsync(Registries.Valid());
        rig.Ieee = FakeIeee.Serving(Registries.Valid((VendorBlock.MaL, "MA-L,3C24F0,New Maker,Somewhere")));
        await rig.Registry.RefreshAsync();

        rig.Time.Advance(TimeSpan.FromDays(1));
        Rig.WriteSnapshot(
            rig.Snapshot,
            Registries.Valid((VendorBlock.MaL, "MA-L,3C24F0,Newer Maker,Somewhere")),
            rig.Time.UtcNow
        );
        VendorRegistry reopened = await rig.ReopenAsync();

        Assert.Equal("Newer Maker", (await reopened.GetTableAsync())?.Find(NewMakerMac)?.Name);
        Assert.Equal(rig.Time.UtcNow, (await reopened.GetStatusAsync()).RefreshedAt);
    }

    [Fact]
    public async Task ADamagedStoredDownload_FallsBackToTheSnapshot()
    {
        await using Rig rig = await Rig.OpenAsync(Registries.Valid());
        rig.Ieee = FakeIeee.Serving(Registries.Valid((VendorBlock.MaL, "MA-L,3C24F0,New Maker,Somewhere")));
        await rig.Registry.RefreshAsync();
        await rig.ExecuteAsync("UPDATE vendor_registry_files SET csv_gzip = X'010203' WHERE registry = 'MA-L'");

        VendorRegistry reopened = await rig.ReopenAsync();

        VendorTable? table = await reopened.GetTableAsync();
        Assert.NotNull(table);
        Assert.Null(table.Find(NewMakerMac));
    }

    public enum Failure
    {
        NotFound,
        ServerErrorOnMam,
        Redirect,
        AnsweredFromElsewhere,
        DeclaredTooLarge,
        StreamsTooMuch,
        HtmlPage,
        JsonPage,
        Truncated,
        WrongHeader,
        ShortRow,
        BadPrefix,
        TooFewRows,
        Unreachable,
        Shrinks,
    }

    private static FakeIeee Answer(Failure failure)
    {
        Dictionary<VendorBlock, byte[]> files = Registries.Valid();

        switch (failure)
        {
            case Failure.NotFound:
                return new FakeIeee(static _ => new HttpResponseMessage(HttpStatusCode.NotFound));

            case Failure.ServerErrorOnMam:
                return Serving(
                    files,
                    VendorBlock.MaM,
                    static _ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                );

            case Failure.Redirect:
                return new FakeIeee(static _ =>
                {
                    HttpResponseMessage response = new(HttpStatusCode.Found);
                    response.Headers.Location = new Uri("https://attacker.example/oui.csv");
                    return response;
                });

            case Failure.AnsweredFromElsewhere:
                return new FakeIeee(_ => new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(files[VendorBlock.MaL]),
                    RequestMessage = new HttpRequestMessage(HttpMethod.Get, "https://attacker.example/oui.csv"),
                });

            case Failure.DeclaredTooLarge:
                return new FakeIeee(static _ =>
                {
                    ByteArrayContent content = new([1]);
                    content.Headers.ContentLength = VendorRegistry.MaxFileBytes + 1L;
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
                });

            case Failure.StreamsTooMuch:
                return new FakeIeee(static _ => new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StreamContent(new EndlessStream()),
                });

            case Failure.HtmlPage:
                files[VendorBlock.MaL] = Encoding.UTF8.GetBytes("<html><body>Rate limited</body></html>");
                break;

            case Failure.JsonPage:
                files[VendorBlock.Iab] = Encoding.UTF8.GetBytes("﻿{\"error\": \"maintenance\"}");
                break;

            case Failure.Truncated:
                files[VendorBlock.MaL] = files[VendorBlock.MaL][..^12];
                break;

            case Failure.WrongHeader:
                files[VendorBlock.MaS] = Encoding.UTF8.GetBytes(
                    "Registry,Assignment,Organization Name\r\n"
                        + Encoding.UTF8.GetString(files[VendorBlock.MaS]).Split("\r\n", 2)[1]
                );
                break;

            case Failure.ShortRow:
                files[VendorBlock.Cid] = Encoding.UTF8.GetBytes(
                    Registries.Header + "CID,0A1B2C\r\n"
                        + Encoding.UTF8.GetString(files[VendorBlock.Cid]).Split("\r\n", 2)[1]
                );
                break;

            case Failure.BadPrefix:
                files[VendorBlock.MaM] = Encoding.UTF8.GetBytes(
                    Registries.Header + "MA-M,3C24F0,Acme,A\r\n"
                        + Encoding.UTF8.GetString(files[VendorBlock.MaM]).Split("\r\n", 2)[1]
                );
                break;

            case Failure.TooFewRows:
                files[VendorBlock.Cid] = Filler(VendorBlock.Cid, 99);
                break;

            case Failure.Unreachable:
                return new FakeIeee(static _ => throw new HttpRequestException("connection refused"));

            case Failure.Shrinks:
                break;
        }

        return FakeIeee.Serving(files);
    }

    private static FakeIeee Serving(
        Dictionary<VendorBlock, byte[]> files,
        VendorBlock odd,
        Func<HttpRequestMessage, HttpResponseMessage> oddAnswer
    )
    {
        return new FakeIeee(request =>
        {
            if (request.RequestUri == VendorBlocks.Address(odd))
                return oddAnswer(request);

            VendorBlock block =
                Enum.GetValues<VendorBlock>().Single(b => request.RequestUri == VendorBlocks.Address(b));
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(files[block]) };
        });
    }

    private static byte[] Filler(VendorBlock block, int rows)
    {
        StringBuilder text = new(Registries.Header);
        Registries.AppendFiller(text, block, rows);
        return Encoding.UTF8.GetBytes(text.ToString());
    }

    /// <summary>A body that never ends and declares no length.</summary>
    private sealed class EndlessStream : Stream
    {
        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            Array.Fill(buffer, (byte)'A', offset, count);
            return count;
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>A registry over a made-up snapshot, a fake IEEE, and a clock the test moves.</summary>
    private sealed class Rig : IAsyncDisposable
    {
        private readonly List<VendorRegistry> _registries = [];
        private readonly ConfigFolder _snapshotFolder = new();
        private DataStore? _data;

        private Rig(ConfigFolder folder, LogManager log)
        {
            Folder = folder;
            Log = log;
            StartedAt = Time.UtcNow;
        }

        public ConfigFolder Folder { get; }

        public LogManager Log { get; }

        public string Snapshot => _snapshotFolder.Path;

        /// <summary>Starts on a whole millisecond, since porter.db keeps times to the millisecond.</summary>
        public ManualTime Time { get; } = new(ManualTime.WholeMillisecondNow());

        public DateTime StartedAt { get; }

        public FakeIeee Ieee { get; set; } = new(static _ => throw new HttpRequestException("not set"));

        public List<(bool Succeeded, string Message)> Refreshes { get; } = [];

        public VendorRegistry Registry => _registries[^1];

        private DataStore Data => _data ?? throw new InvalidOperationException("Not opened.");

        public static async Task<Rig> OpenAsync(
            IReadOnlyDictionary<VendorBlock, byte[]> snapshot,
            TimeSpan? snapshotAge = null
        )
        {
            ConfigFolder folder = new();
            Rig rig = new(folder, new LogManager(false, folder.Path));
            try
            {
                WriteSnapshot(rig.Snapshot, snapshot, rig.Time.UtcNow - (snapshotAge ?? TimeSpan.FromDays(40)));
                await rig.ReopenAsync();
            }
            catch
            {
                await rig.DisposeAsync();
                throw;
            }

            return rig;
        }

        public static void WriteSnapshot(string folder, IReadOnlyDictionary<VendorBlock, byte[]> files, DateTime at)
        {
            foreach (KeyValuePair<VendorBlock, byte[]> file in files)
            {
                using FileStream stream = File.Create(Path.Combine(folder, VendorBlocks.FileName(file.Key) + ".gz"));
                using GZipStream gzip = new(stream, CompressionLevel.Fastest);
                gzip.Write(file.Value);
            }

            File.WriteAllText(
                Path.Combine(folder, "snapshot.txt"),
                at.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'", CultureInfo.InvariantCulture) + "\n"
            );
        }

        /// <summary>Opens porter.db and the registry again, as a restart does.</summary>
        public async Task<VendorRegistry> ReopenAsync()
        {
            if (_registries.Count > 0)
                await Registry.DisposeAsync();

            _data?.Dispose();
            _data = await DataStore.OpenAsync(Folder.Path, TestContext.Current.CancellationToken);
            VendorRegistry registry = await VendorRegistry.OpenAsync(
                _data.Porter,
                Snapshot,
                Log,
                () => new Shared(Ieee),
                Time,
                TestContext.Current.CancellationToken
            );
            registry.Refreshed += (succeeded, message) => Refreshes.Add((succeeded, message));
            registry.Start();
            _registries.Add(registry);
            return registry;
        }

        /// <summary>The registries porter.db holds a stored download for, in order.</summary>
        public Task<List<string>> StoredRegistriesAsync() =>
            Data.Porter.RunAsync(
                static async (c, ct) => await VendorRegistryCommands.SelectVendorRegistryFilesAsync(c, ct)
                    .Select(static row => row.Registry)
                    .Order(StringComparer.Ordinal)
                    .ToListAsync(ct),
                CancellationToken.None
            );

        public Task ExecuteAsync(string sql) =>
            Data.Porter.RunAsync(
                async (c, ct) =>
                {
                    await using SqliteCommand command = c.CreateCommand();
                    command.CommandText = sql;
                    await command.ExecuteNonQueryAsync(ct);
                },
                CancellationToken.None
            );

        public async ValueTask DisposeAsync()
        {
            if (_registries.Count > 0)
                await Registry.DisposeAsync();

            _data?.Dispose();

            await Log.DisposeAsync();
            Folder.Dispose();
            _snapshotFolder.Dispose();
        }

        /// <summary>Keeps the fake alive when the registry's client disposes its handler.</summary>
        private sealed class Shared(HttpMessageHandler inner) : DelegatingHandler(inner)
        {
            protected override void Dispose(bool disposing)
            {
            }
        }
    }
}
