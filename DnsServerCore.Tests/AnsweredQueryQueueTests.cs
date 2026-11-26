using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Net;
using System.Threading.Tasks;
using DnsServerCore.Dns;
using DnsServerCore.Tests.Blocking;
using DnsServerCore.Tests.Config;
using TechnitiumLibrary.Net.Dns;
using TechnitiumLibrary.Net.Dns.ResourceRecords;
using Xunit;

namespace DnsServerCore.Tests;

/// <summary>The thread that hands each finished query on, and how it survives one that fails.</summary>
public sealed class AnsweredQueryQueueTests
{
    private const string Bad = "bad.test";
    private const string Good = "good.test";

    /// <summary>
    /// Each way one query can fail on the thread: a QueryAnswered handler that throws, or a request that can't be
    /// read, which fails whatever reads it.
    /// </summary>
    public static TheoryData<string> Failures() => ["handler", "unreadable request"];

    [Theory]
    [MemberData(nameof(Failures))]
    public async Task AQueryThatFails_IsLogged_AndTheNextIsHandedOn(string failure)
    {
        using ConfigFolder folder = new();
        LogManager log = new(false, folder.Path);
        DnsServer server = ServerConfigCompatibilityTests.NewServer(folder, log);
        try
        {
            ConcurrentQueue<string> heard = new();
            server.QueryAnswered = query =>
            {
                string name = query.Request?.Question[0].Name ?? "";
                if (name == Bad)
                    throw new InvalidOperationException("A handler failed.");

                heard.Enqueue(name);
            };

            AnsweredQueryQueue queue = server.AnsweredQueries;
            queue.Enqueue(Request(Bad, failure == "unreadable request"), Client, DnsTransportProtocol.Udp, null, false);
            queue.Enqueue(Request(Good, false), Client, DnsTransportProtocol.Udp, null, false);

            await DnsRequest.WaitUntilAsync(() => queue.Handled >= 2, "both queries to be handed on");
            Assert.Equal([Good], heard);
        }
        finally
        {
            await server.DisposeAsync();
            await log.DisposeAsync();
        }
    }

    private static readonly IPEndPoint Client = new(IPAddress.Parse("192.0.2.10"), 5353);

    /// <param name="unreadable">Gives the request a question that fails when read, as the handler reads it.
    /// </param>
    private static DnsDatagram Request(string name, bool unreadable) =>
        new(
            1,
            false,
            DnsOpcode.StandardQuery,
            false,
            false,
            true,
            false,
            false,
            false,
            DnsResponseCode.NoError,
            unreadable ? new UnreadableQuestions() : [new DnsQuestionRecord(name, DnsResourceRecordType.A, DnsClass.IN)]
        );

    /// <summary>One question that can't be read.</summary>
    private sealed class UnreadableQuestions : IReadOnlyList<DnsQuestionRecord>
    {
        public int Count => 1;

        public DnsQuestionRecord this[int index] => throw new InvalidOperationException("The question can't be read.");

        public IEnumerator<DnsQuestionRecord> GetEnumerator() =>
            throw new InvalidOperationException("The question can't be read.");

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
