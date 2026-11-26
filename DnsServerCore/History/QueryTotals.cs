#nullable enable

using System.Collections.Generic;
using System.Net;
using DnsServerCore.ApplicationCommon;
using TechnitiumLibrary.Net.Dns;

namespace DnsServerCore.History;

/// <summary>
/// Every query counted since the server started, as upstream's Prometheus metrics counted them: a query its upstream
/// blocked is both resolved, or cached, and blocked, and <c>Clients</c> is how many client addresses got an answer.
/// </summary>
internal readonly record struct QueryTotals(
    long Queries,
    long NoError,
    long ServerFailure,
    long NxDomain,
    long Refused,
    long Authoritative,
    long Recursive,
    long Cached,
    long Blocked,
    long Dropped,
    long Clients
);

/// <summary>Adds up <see cref="QueryTotals"/>. The caller holds a lock around every call.</summary>
internal sealed class QueryTotalsCounter
{
    private readonly HashSet<IPAddress> _clients = [];
    private long _queries;
    private long _noError;
    private long _serverFailure;
    private long _nxDomain;
    private long _refused;
    private long _authoritative;
    private long _recursive;
    private long _cached;
    private long _blocked;
    private long _dropped;

    public QueryTotals Totals =>
        new(
            _queries,
            _noError,
            _serverFailure,
            _nxDomain,
            _refused,
            _authoritative,
            _recursive,
            _cached,
            _blocked,
            _dropped,
            _clients.Count
        );

    /// <param name="rcode">Null for a dropped query.</param>
    public void Add(DnsServerResponseType type, DnsResponseCode? rcode, IPAddress client)
    {
        _queries++;
        if (type == DnsServerResponseType.Dropped)
        {
            _dropped++;
            return;
        }

        switch (rcode)
        {
            case DnsResponseCode.NoError:
                _noError++;
                break;

            case DnsResponseCode.ServerFailure:
                _serverFailure++;
                break;

            case DnsResponseCode.NxDomain:
                _nxDomain++;
                break;

            case DnsResponseCode.Refused:
                _refused++;
                break;
        }

        switch (type)
        {
            case DnsServerResponseType.Authoritative:
                _authoritative++;
                break;

            case DnsServerResponseType.Recursive:
                _recursive++;
                break;

            case DnsServerResponseType.Cached:
                _cached++;
                break;

            case DnsServerResponseType.Blocked:
                _blocked++;
                break;

            case DnsServerResponseType.UpstreamBlocked:
                _recursive++;
                _blocked++;
                break;

            case DnsServerResponseType.UpstreamBlockedCached:
                _cached++;
                _blocked++;
                break;
        }

        _clients.Add(client.IsIPv4MappedToIPv6 ? client.MapToIPv4() : client);
    }
}
