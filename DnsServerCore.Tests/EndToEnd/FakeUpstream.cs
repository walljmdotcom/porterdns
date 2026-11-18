using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using TechnitiumLibrary.Net.Dns;
using TechnitiumLibrary.Net.Dns.ResourceRecords;

namespace DnsServerCore.Tests.EndToEnd;

/// <summary>
/// A DNS server on a loopback UDP port the OS picks. It answers from a table and counts every query
/// by name and type. A name missing from the table gets NXDOMAIN, and a listed name asked for a type
/// it lacks gets an empty NOERROR, both with an SOA so the answer can be cached.
/// </summary>
internal sealed class FakeUpstream : IAsyncDisposable
{
    private const uint NegativeTtl = 300;

    private readonly UdpClient _udp = new(new IPEndPoint(IPAddress.Loopback, 0));
    private readonly CancellationTokenSource _stop = new();
    private readonly ConcurrentDictionary<string, byte> _names = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<(string Name, DnsResourceRecordType Type), DnsResourceRecord[]> _answers =
        new(QuestionComparer.Instance);
    private readonly ConcurrentDictionary<(string Name, DnsResourceRecordType Type), int> _counts =
        new(QuestionComparer.Instance);
    private readonly Task _loop;
    private long _total;

    public FakeUpstream()
    {
        EndPoint = (IPEndPoint)(_udp.Client.LocalEndPoint ?? throw new InvalidOperationException("Not bound."));
        _loop = Task.Run(ServeAsync);
    }

    public IPEndPoint EndPoint { get; }

    public long TotalQueries => Interlocked.Read(ref _total);

    /// <summary>Sets the answer for one name and type, replacing any earlier answer for the pair.</summary>
    public void Set(string name, DnsResourceRecordType type, params DnsResourceRecord[] answer)
    {
        _answers[(name, type)] = answer;
        _names[name] = 0;
    }

    public void SetAddress(string name, string address, uint ttl = 300)
    {
        DnsARecordData data = new(IPAddress.Parse(address));
        DnsResourceRecord record = new(name, DnsResourceRecordType.A, DnsClass.IN, ttl, data);
        Set(name, DnsResourceRecordType.A, record);
    }

    public int QueriesFor(string name, DnsResourceRecordType type = DnsResourceRecordType.A) =>
        _counts.TryGetValue((name, type), out int count) ? count : 0;

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _udp.Dispose();

        try
        {
            await _loop;
        }
        catch (OperationCanceledException)
        {
        }

        _stop.Dispose();
    }

    private async Task ServeAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            UdpReceiveResult received;
            try
            {
                received = await _udp.ReceiveAsync(_stop.Token);
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
            {
                return;
            }
            catch (SocketException)
            {
                // A reply to a client that already went away comes back as a connection reset.
                continue;
            }

            DnsDatagram request;
            try
            {
                request = DnsDatagram.ReadFrom(new MemoryStream(received.Buffer));
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or EndOfStreamException)
            {
                continue;
            }

            if (request.IsResponse || request.Question.Count != 1)
                continue;

            DnsQuestionRecord question = request.Question[0];
            Interlocked.Increment(ref _total);
            _counts.AddOrUpdate((question.Name, question.Type), 1, static (_, count) => count + 1);

            byte[] reply = Answer(request, question);
            try
            {
                await _udp.SendAsync(reply, received.RemoteEndPoint, _stop.Token);
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
            {
                return;
            }
            catch (SocketException)
            {
            }
        }
    }

    private byte[] Answer(DnsDatagram request, DnsQuestionRecord question)
    {
        DnsResponseCode code = DnsResponseCode.NxDomain;
        IReadOnlyList<DnsResourceRecord>? answer = null;

        if (_names.ContainsKey(question.Name))
        {
            code = DnsResponseCode.NoError;
            if (_answers.TryGetValue((question.Name, question.Type), out DnsResourceRecord[]? records))
                answer = records;
        }

        IReadOnlyList<DnsResourceRecord>? authority = answer is null ? [Soa(question.Name)] : null;

        DnsDatagram response = new(
            request.Identifier,
            true,
            DnsOpcode.StandardQuery,
            true,
            false,
            request.RecursionDesired,
            true,
            false,
            false,
            code,
            request.Question,
            answer,
            authority,
            null,
            request.EDNS is null ? ushort.MinValue : (ushort)1232
        );

        using MemoryStream stream = new();
        response.WriteTo(stream);
        return stream.ToArray();
    }

    private static DnsResourceRecord Soa(string name)
    {
        int dot = name.LastIndexOf('.');
        string zone = dot < 0 ? name : name[(dot + 1)..];

        return new DnsResourceRecord(
            zone,
            DnsResourceRecordType.SOA,
            DnsClass.IN,
            NegativeTtl,
            new DnsSOARecordData("ns." + zone, "hostmaster." + zone, 1, 3600, 600, 86400, NegativeTtl)
        );
    }

    private sealed class QuestionComparer : IEqualityComparer<(string Name, DnsResourceRecordType Type)>
    {
        public static QuestionComparer Instance => field ??= new();

        public bool Equals((string Name, DnsResourceRecordType Type) x, (string Name, DnsResourceRecordType Type) y) =>
            x.Type == y.Type && StringComparer.OrdinalIgnoreCase.Equals(x.Name, y.Name);

        public int GetHashCode((string Name, DnsResourceRecordType Type) obj) =>
            HashCode.Combine(StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Name), obj.Type);
    }
}
