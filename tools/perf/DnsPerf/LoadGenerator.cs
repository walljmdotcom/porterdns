using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace DnsPerf;

internal sealed record LoadOptions(
    IPEndPoint Server,
    int QueriesPerSecond,
    TimeSpan Duration,
    double HitRatio,
    int HotNames,
    TimeSpan Timeout,
    int Sockets,
    int Clients
);

/// <param name="Answers">Each answered query's send time, as a <see cref="Stopwatch"/> timestamp, and latency.</param>
/// <param name="LostSentAt">The send time of each query that timed out, where it is known.</param>
internal sealed record LoadResult(
    long Sent,
    long Answered,
    long TimedOut,
    long[] ResponseCodes,
    double[] SortedLatenciesMs,
    TimeSpan SendTime,
    (long SentAt, double LatencyMs)[] Answers,
    long[] LostSentAt
)
{
    public double Percentile(double fraction) => Percentile(SortedLatenciesMs, fraction);

    public static double Percentile(double[] sorted, double fraction) =>
        sorted.Length == 0 ? double.NaN : sorted[Math.Min(sorted.Length - 1, (int)(fraction * sorted.Length))];

    /// <summary>
    /// The latencies, sorted, of the queries sent from <paramref name="from"/> to <paramref name="to"/>, and how many
    /// sent then timed out; or of every other query, when <paramref name="inside"/> is false.
    /// </summary>
    public (double[] SortedLatenciesMs, long TimedOut) Window(long from, long to, bool inside)
    {
        List<double> latencies = [];
        foreach ((long sentAt, double ms) in Answers)
        {
            if (((sentAt >= from) && (sentAt <= to)) == inside)
                latencies.Add(ms);
        }

        long lost = 0;
        foreach (long sentAt in LostSentAt)
        {
            if (((sentAt >= from) && (sentAt <= to)) == inside)
                lost++;
        }

        double[] sorted = [.. latencies];
        Array.Sort(sorted);
        return (sorted, lost);
    }
}

/// <summary>
/// Sends UDP A queries at a fixed rate whether or not earlier ones were answered, so a slow server
/// shows up as latency and timeouts rather than as a lower send rate. A hit is one of a small set of
/// names asked for before the run starts; a miss is a name never asked for before.
/// </summary>
/// <remarks>
/// With <see cref="LoadOptions.Clients"/> above 0, each query carries an EDNS client subnet option with
/// a /32 address from 10.0.0.1 up, in turn. A server that trusts loopback as its reverse proxy takes
/// that address as the client's, so the queries reach its rate limit check, which skips loopback.
/// </remarks>
internal static class LoadGenerator
{
    public const string Zone = "perf.example";

    private const int MaxPacket = 512;
    private const uint FirstClient = 0x0A000001;

    /// <summary>Asks for each hot name once, so later queries for them are cache hits.</summary>
    public static int Warm(IPEndPoint server, int hotNames, TimeSpan timeout)
    {
        using Socket socket = Connect(server);
        socket.ReceiveTimeout = (int)timeout.TotalMilliseconds;
        Span<byte> query = stackalloc byte[MaxPacket];
        Span<byte> reply = stackalloc byte[MaxPacket];
        int answered = 0;

        for (int i = 0; i < hotNames; i++)
        {
            for (int attempt = 0; attempt < 3; attempt++)
            {
                ushort id = (ushort)Random.Shared.Next(ushort.MaxValue + 1);
                int length = WriteQuery(query, id, HotName(i), null);
                socket.Send(query[..length]);

                if (TryReceive(socket, reply, out int received) && received >= 12 && ReadId(reply) == id)
                {
                    answered++;
                    break;
                }
            }
        }

        return answered;
    }

    /// <summary>
    /// Asks for a new name from <paramref name="blockedName"/> each time, so no answer comes from the
    /// cache, until one is answered as blocked (NXDOMAIN, or the address 0.0.0.0) or <paramref name="wait"/>
    /// passes.
    /// </summary>
    public static bool WaitUntilBlocked(
        IPEndPoint server,
        Func<int, string> blockedName,
        TimeSpan wait,
        TimeSpan timeout
    )
    {
        using Socket socket = Connect(server);
        socket.ReceiveTimeout = (int)timeout.TotalMilliseconds;
        Span<byte> query = stackalloc byte[MaxPacket];
        Span<byte> reply = stackalloc byte[MaxPacket];
        Stopwatch elapsed = Stopwatch.StartNew();

        for (int i = 0; elapsed.Elapsed < wait; i++)
        {
            ushort id = (ushort)Random.Shared.Next(ushort.MaxValue + 1);
            socket.Send(query[..WriteQuery(query, id, blockedName(i), null)]);

            if (TryReceive(socket, reply, out int received) && received >= 16 && ReadId(reply) == id)
            {
                bool nxDomain = (reply[3] & 0x0F) == 3;
                bool anyAddress = BinaryPrimitives.ReadUInt16BigEndian(reply[6..]) > 0
                    && BinaryPrimitives.ReadUInt32BigEndian(reply[(received - 4)..]) == 0;
                if (nxDomain || anyAddress)
                    return true;
            }

            Thread.Sleep(200);
        }

        return false;
    }

    /// <param name="options">What to send, where, and for how long.</param>
    /// <param name="sendFinished">Called when the last query is sent, before waiting out the timeout.</param>
    /// <param name="cancellationToken">Stops sending early.</param>
    public static LoadResult Run(LoadOptions options, Action? sendFinished, CancellationToken cancellationToken)
    {
        string runTag = Convert.ToHexString(BitConverter.GetBytes(Random.Shared.Next())).ToLowerInvariant();
        string[] hot = new string[options.HotNames];
        for (int i = 0; i < hot.Length; i++)
            hot[i] = HotName(i);

        Lane[] lanes = new Lane[options.Sockets];
        for (int i = 0; i < lanes.Length; i++)
            lanes[i] = new Lane(Connect(options.Server));

        using CancellationTokenSource stopReceiving = new();
        Thread[] receivers = new Thread[lanes.Length];
        for (int i = 0; i < lanes.Length; i++)
        {
            Lane lane = lanes[i];
            receivers[i] = new Thread(() => lane.Receive(stopReceiving.Token)) { IsBackground = true };
            receivers[i].Start();
        }

        Span<byte> query = stackalloc byte[MaxPacket];
        Stopwatch clock = Stopwatch.StartNew();
        long sent = 0;
        long misses = 0;

        while (!cancellationToken.IsCancellationRequested)
        {
            TimeSpan elapsed = clock.Elapsed;
            if (elapsed >= options.Duration)
                break;

            long due = (long)(elapsed.TotalSeconds * options.QueriesPerSecond);
            for (; sent < due; sent++)
            {
                string name = Random.Shared.NextDouble() < options.HitRatio
                    ? hot[Random.Shared.Next(hot.Length)]
                    : $"m{misses++}-{runTag}.{Zone}";

                uint? client = options.Clients > 0 ? FirstClient + (uint)(sent % options.Clients) : null;
                lanes[sent % lanes.Length].Send(query, name, client);
            }

            Thread.Sleep(1);
        }

        TimeSpan sendTime = clock.Elapsed;
        sendFinished?.Invoke();

        // Replies still on their way get the full timeout before being counted as lost.
        Thread.Sleep(options.Timeout);
        stopReceiving.Cancel();
        foreach (Thread receiver in receivers)
            receiver.Join();

        long answered = 0;
        long timedOut = 0;
        long[] codes = new long[16];
        List<double> latencies = [];
        List<(long SentAt, double LatencyMs)> answers = [];
        List<long> lost = [];
        long timeoutTicks = (long)(options.Timeout.TotalSeconds * Stopwatch.Frequency);

        foreach (Lane lane in lanes)
        {
            timedOut += lane.Unanswered() + lane.Late(timeoutTicks);
            lane.AddUnansweredSentAt(lost);
            foreach ((long sentAt, long ticks, int code) in lane.Replies)
            {
                if (ticks > timeoutTicks)
                {
                    lost.Add(sentAt);
                    continue;
                }

                answered++;
                codes[code]++;
                double ms = ticks * 1000.0 / Stopwatch.Frequency;
                latencies.Add(ms);
                answers.Add((sentAt, ms));
            }

            lane.Dispose();
        }

        double[] sorted = [.. latencies];
        Array.Sort(sorted);
        return new LoadResult(sent, answered, timedOut, codes, sorted, sendTime, [.. answers], [.. lost]);
    }

    private static string HotName(int index) => $"h{index}.{Zone}";

    private static Socket Connect(IPEndPoint server)
    {
        Socket socket = new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        socket.Connect(server);
        return socket;
    }

    private static bool TryReceive(Socket socket, Span<byte> buffer, out int received)
    {
        try
        {
            received = socket.Receive(buffer);
            return true;
        }
        catch (SocketException)
        {
            received = 0;
            return false;
        }
    }

    private static ushort ReadId(ReadOnlySpan<byte> packet) => BinaryPrimitives.ReadUInt16BigEndian(packet);

    /// <summary>
    /// Writes a query with recursion desired, and returns its length. EDNS is added only to carry a
    /// <paramref name="client"/> address as a client subnet option.
    /// </summary>
    private static int WriteQuery(Span<byte> buffer, ushort id, string name, uint? client)
    {
        BinaryPrimitives.WriteUInt16BigEndian(buffer, id);
        BinaryPrimitives.WriteUInt16BigEndian(buffer[2..], 0x0100);
        BinaryPrimitives.WriteUInt16BigEndian(buffer[4..], 1);
        buffer[6..12].Clear();
        if (client is not null)
            BinaryPrimitives.WriteUInt16BigEndian(buffer[10..], 1);

        int offset = 12;
        foreach (Range label in name.AsSpan().Split('.'))
        {
            int written = Encoding.ASCII.GetBytes(name.AsSpan()[label], buffer[(offset + 1)..]);
            buffer[offset] = (byte)written;
            offset += 1 + written;
        }

        buffer[offset++] = 0;
        BinaryPrimitives.WriteUInt16BigEndian(buffer[offset..], 1);
        BinaryPrimitives.WriteUInt16BigEndian(buffer[(offset + 2)..], 1);
        offset += 4;

        if (client is { } address)
            offset += WriteClientSubnet(buffer[offset..], address);

        return offset;
    }

    /// <summary>An OPT record holding one client subnet option for an IPv4 /32.</summary>
    private static int WriteClientSubnet(Span<byte> buffer, uint address)
    {
        buffer[0] = 0;
        BinaryPrimitives.WriteUInt16BigEndian(buffer[1..], 41);
        BinaryPrimitives.WriteUInt16BigEndian(buffer[3..], 1232);
        BinaryPrimitives.WriteUInt32BigEndian(buffer[5..], 0);
        BinaryPrimitives.WriteUInt16BigEndian(buffer[9..], 12);
        BinaryPrimitives.WriteUInt16BigEndian(buffer[11..], 8);
        BinaryPrimitives.WriteUInt16BigEndian(buffer[13..], 8);
        BinaryPrimitives.WriteUInt16BigEndian(buffer[15..], 1);
        buffer[17] = 32;
        buffer[18] = 0;
        BinaryPrimitives.WriteUInt32BigEndian(buffer[19..], address);
        return 23;
    }

    /// <summary>
    /// One client socket. Each query's send time sits in the slot for its ID until the reply clears it,
    /// so a slot still set at the end is a query that was never answered.
    /// </summary>
    private sealed class Lane : IDisposable
    {
        private readonly Socket _socket;
        private readonly long[] _sentAt = new long[ushort.MaxValue + 1];
        private long _overwritten;
        private ushort _nextId;

        public Lane(Socket socket)
        {
            _socket = socket;
        }

        public List<(long SentAt, long Ticks, int Code)> Replies { get; } = [];

        public void Send(Span<byte> buffer, string name, uint? client)
        {
            ushort id = _nextId++;
            int length = WriteQuery(buffer, id, name, client);

            // A slot still set when its ID comes round again belongs to a query that was never answered.
            if (Interlocked.Exchange(ref _sentAt[id], Stopwatch.GetTimestamp()) != 0)
                _overwritten++;

            try
            {
                _socket.Send(buffer[..length]);
            }
            catch (SocketException)
            {
                // Linux reports an earlier ICMP error on the next send. The slot stays set, so the
                // query counts as unanswered.
            }
        }

        public void Receive(CancellationToken cancellationToken)
        {
            _socket.ReceiveTimeout = 200;
            byte[] buffer = new byte[MaxPacket];

            while (!cancellationToken.IsCancellationRequested)
            {
                if (!TryReceive(_socket, buffer, out int received) || received < 12)
                    continue;

                long now = Stopwatch.GetTimestamp();
                long sentAt = Interlocked.Exchange(ref _sentAt[ReadId(buffer)], 0);
                if (sentAt == 0)
                    continue;

                Replies.Add((sentAt, now - sentAt, buffer[3] & 0x0F));
            }
        }

        public long Unanswered()
        {
            long count = _overwritten;
            foreach (long sentAt in _sentAt)
            {
                if (sentAt != 0)
                    count++;
            }

            return count;
        }

        /// <summary>Adds the send time of each query still waiting for its reply; an overwritten one's is gone.
        /// </summary>
        public void AddUnansweredSentAt(List<long> sentAts)
        {
            foreach (long sentAt in _sentAt)
            {
                if (sentAt != 0)
                    sentAts.Add(sentAt);
            }
        }

        public long Late(long timeoutTicks)
        {
            long count = 0;
            foreach ((_, long ticks, _) in Replies)
            {
                if (ticks > timeoutTicks)
                    count++;
            }

            return count;
        }

        public void Dispose() => _socket.Dispose();
    }
}
