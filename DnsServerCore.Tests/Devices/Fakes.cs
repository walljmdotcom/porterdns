using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using DnsServerCore.Devices;

namespace DnsServerCore.Tests.Devices;

/// <summary>An ARP table a test fills in.</summary>
internal sealed class FakeArpSource : IArpSource
{
    private volatile IReadOnlyList<ArpEntry> _entries = [];

    public void Set(params (string Address, string Mac)[] entries)
    {
        List<ArpEntry> parsed = [];
        foreach ((string address, string mac) in entries)
        {
            if (!MacAddress.TryParse(mac, out MacAddress value))
                throw new ArgumentException("Not a MAC: " + mac, nameof(entries));

            parsed.Add(new ArpEntry(IPAddress.Parse(address), value));
        }

        _entries = parsed;
    }

    Task<IReadOnlyList<ArpEntry>> IArpSource.ReadAsync(CancellationToken cancellationToken) =>
        Task.FromResult(_entries);
}

/// <summary>
/// A clock a test moves by hand, in the time zone the test gives or the host's. Timers made from it never fire.
/// </summary>
internal sealed class ManualTime : TimeProvider
{
    private readonly TimeZoneInfo _zone;
    private DateTimeOffset _now;

    public ManualTime(DateTime start, TimeZoneInfo? zone = null)
    {
        _now = new DateTimeOffset(start, TimeSpan.Zero);
        _zone = zone ?? TimeZoneInfo.Local;
    }

    public DateTime UtcNow => _now.UtcDateTime;

    public override TimeZoneInfo LocalTimeZone => _zone;

    /// <summary>Now, cut to the millisecond, the precision porter.db keeps times at.</summary>
    public static DateTime WholeMillisecondNow()
    {
        DateTime now = DateTime.UtcNow;
        return new DateTime(now.Ticks - (now.Ticks % TimeSpan.TicksPerMillisecond), DateTimeKind.Utc);
    }

    public void Advance(TimeSpan by) => _now += by;

    public override DateTimeOffset GetUtcNow() => _now;

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
        new IdleTimer();

    private sealed class IdleTimer : ITimer
    {
        public bool Change(TimeSpan dueTime, TimeSpan period) => true;

        public void Dispose()
        {
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

/// <summary>The real clock in a time zone the test picks, so the server's day doesn't depend on the host's zone.</summary>
internal sealed class ZonedClock : TimeProvider
{
    private readonly TimeZoneInfo _zone;

    public ZonedClock(TimeZoneInfo zone)
    {
        _zone = zone;
    }

    public override TimeZoneInfo LocalTimeZone => _zone;
}

/// <summary>Stands in for standards-oui.ieee.org. Answers each registry's address with what a test gives it.</summary>
internal sealed class FakeIeee : HttpMessageHandler
{
    private readonly Func<HttpRequestMessage, HttpResponseMessage> _answer;

    public FakeIeee(Func<HttpRequestMessage, HttpResponseMessage> answer)
    {
        _answer = answer;
    }

    /// <summary>Every address asked for, in order, across every handler made from one factory.</summary>
    public ConcurrentQueue<Uri> Requested { get; } = new();

    /// <summary>A factory whose requests all fail as if the network were down.</summary>
    public static VendorHttpHandlerFactory Unreachable { get; } =
        static () => new FakeIeee(static _ => throw new HttpRequestException("no network in tests"));

    /// <summary>Serves each registry's file from <paramref name="files"/>, and 404 for anything else.</summary>
    public static FakeIeee Serving(IReadOnlyDictionary<VendorBlock, byte[]> files) =>
        new(request =>
        {
            foreach (KeyValuePair<VendorBlock, byte[]> file in files)
            {
                if (request.RequestUri == VendorBlocks.Address(file.Key))
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(file.Value) };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

    protected override Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken
    )
    {
        if (request.RequestUri is Uri uri)
            Requested.Enqueue(uri);

        HttpResponseMessage response = _answer(request);
        response.RequestMessage ??= request;
        return Task.FromResult(response);
    }
}

/// <summary>Registry files made up for tests, in IEEE's format.</summary>
internal static class Registries
{
    public const string Header = "Registry,Assignment,Organization Name,Organization Address\r\n";

    /// <summary>The registry the file's Registry column names, such as MA-L.</summary>
    public static VendorBlock Block(string registry) =>
        Enum.GetValues<VendorBlock>().Single(block => VendorBlocks.RegistryName(block) == registry);

    /// <summary>Each registry with its minimum row count, plus <paramref name="rows"/> added to their files.</summary>
    public static Dictionary<VendorBlock, byte[]> Valid(params (VendorBlock Block, string Line)[] rows)
    {
        Dictionary<VendorBlock, byte[]> files = [];

        foreach (VendorBlock block in VendorBlocks.All)
        {
            StringBuilder text = new(Header);
            foreach ((VendorBlock rowBlock, string line) in rows)
            {
                if (rowBlock == block)
                    text.Append(line).Append("\r\n");
            }

            AppendFiller(text, block, VendorBlocks.MinimumRows(block));
            files[block] = Encoding.UTF8.GetBytes(text.ToString());
        }

        return files;
    }

    /// <summary>
    /// Rows numbered up from a prefix whose first hex digit is E, which no test MAC starts with, so they never match
    /// a test's MAC.
    /// </summary>
    public static void AppendFiller(StringBuilder text, VendorBlock block, int count, int start = 0)
    {
        int digits = VendorBlocks.PrefixBits(block) / 4;
        ulong top = 0xEUL << ((digits - 1) * 4);

        for (int i = start; i < start + count; i++)
        {
            string prefix = (top + (ulong)i).ToString("X" + digits, CultureInfo.InvariantCulture);
            text.Append(VendorBlocks.RegistryName(block)).Append(',').Append(prefix).Append(",Filler ")
                .Append(i).Append(",Somewhere\r\n");
        }
    }
}
