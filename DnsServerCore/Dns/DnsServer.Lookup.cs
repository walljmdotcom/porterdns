#nullable enable

using System;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using TechnitiumLibrary.Net.Dns;

namespace DnsServerCore.Dns;

public sealed partial class DnsServer
{
    // Read where blocking is decided. An AsyncLocal reaches that check through every path a request takes without
    // a parameter on each method between, and it only flows into work this lookup starts.
    private static readonly AsyncLocal<bool> _lookupBypassesBlocking = new();

    private static bool LookupBypassesBlocking => _lookupBypassesBlocking.Value;

    /// <summary>
    /// Answers <paramref name="request"/> the way the server answers a client at <paramref name="clientEndPoint"/>
    /// whose query arrived over <paramref name="protocol"/>: request controllers, recursion access, zones, blocking,
    /// and the cache all apply as they would to that client. The query never touches a socket, so the query log and
    /// statistics don't see it.
    /// </summary>
    /// <param name="bypassBlocking">Answers as if no block list, blocked zone, or blocking app matched.</param>
    /// <returns>The response, or null when the server drops the query.</returns>
    /// <exception cref="TimeoutException">No answer within <paramref name="timeout"/>.</exception>
    internal async Task<DnsDatagram?> LookupAsync(
        DnsDatagram request,
        IPEndPoint clientEndPoint,
        DnsTransportProtocol protocol,
        bool bypassBlocking,
        TimeSpan timeout,
        CancellationToken cancellationToken
    )
    {
        _lookupBypassesBlocking.Value = bypassBlocking;
        Task<DnsDatagram> answer = ProcessRequestAsync(
            request,
            clientEndPoint,
            protocol,
            IsRecursionAllowed(clientEndPoint.Address)
        );

        return await answer.WaitAsync(timeout, cancellationToken);
    }
}
