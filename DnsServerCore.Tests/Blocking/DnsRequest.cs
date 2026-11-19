using System;
using System.Diagnostics;
using System.Threading.Tasks;
using TechnitiumLibrary.Net.Dns;
using TechnitiumLibrary.Net.Dns.ResourceRecords;
using Xunit;

namespace DnsServerCore.Tests.Blocking;

internal static class DnsRequest
{
    public static DnsDatagram For(string name, DnsResourceRecordType type = DnsResourceRecordType.A) =>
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
            // Unvalidated, so a test can ask about a name that a malformed list line held.
            [new DnsQuestionRecord(name, type, DnsClass.IN, validateName: false)]
        );

    /// <summary>
    /// A request as the server hands it to a blocking handler after it arrived on
    /// <paramref name="localEndPoint"/>.
    /// </summary>
    public static DnsDatagram ArrivedOn(NameServerAddress localEndPoint, string name)
    {
        DnsDatagram request = For(name);
        request.SetMetadata(localEndPoint);
        return request;
    }

    /// <summary>
    /// Lists load on a thread pool item the caller cannot await, so tests poll for a domain the list
    /// is known to decide.
    /// </summary>
    public static async Task WaitUntilAsync(Func<Task<bool>> condition, string what, TimeSpan? timeout = null)
    {
        TimeSpan limit = timeout ?? TimeSpan.FromSeconds(20);
        Stopwatch elapsed = Stopwatch.StartNew();
        while (!await condition())
        {
            if (elapsed.Elapsed > limit)
                Assert.Fail("Timed out waiting for " + what);

            await Task.Delay(10, TestContext.Current.CancellationToken);
        }
    }

    public static Task WaitUntilAsync(Func<bool> condition, string what, TimeSpan? timeout = null) =>
        WaitUntilAsync(() => Task.FromResult(condition()), what, timeout);
}
