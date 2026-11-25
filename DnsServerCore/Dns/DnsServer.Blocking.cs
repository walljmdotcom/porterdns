#nullable enable

using System;
using System.Collections.Generic;
using System.Net;
using DnsServerCore.ApplicationCommon;
using DnsServerCore.Blocking;
using DnsServerCore.Dns.ResourceRecords;
using TechnitiumLibrary.Net;
using TechnitiumLibrary.Net.Dns;
using TechnitiumLibrary.Net.Dns.EDnsOptions;
using TechnitiumLibrary.Net.Dns.ResourceRecords;

namespace DnsServerCore.Dns;

/// <summary>
/// Blocking in the query path: a name the blocking allows is answered, a name it blocks gets the blocked answer, and
/// a name it has nothing on is resolved, with each CNAME in the answer checked the same way.
/// </summary>
public sealed partial class DnsServer
{
    /// <summary>The SOA a blocked answer carries, named for this server, with the blocked answer's TTL as minimum.</summary>
    private readonly DnsSOARecordDataExtended _blockingSoaRecord;

    /// <summary>
    /// The core blocking, set by the web service once porter.db is open. Null in a server without it, which then
    /// decides nothing here.
    /// </summary>
    internal BlockingManager? Blocking { get; set; }

    /// <summary>
    /// The lists DNS_SERVER_BLOCK_LIST_URLS named when this start took the defaults, for the blocking's first import.
    /// Empty otherwise.
    /// </summary>
    internal IReadOnlyList<string> FirstStartBlockListUrls { get; private set; } = [];

    /// <summary>
    /// True when the request needs no blocking check, including on the CNAMEs in its answer: the lookup bypasses
    /// blocking, blocking doesn't apply to this client, or the blocking allows the name. Counts the hit.
    /// </summary>
    private bool IsAllowed(DnsDatagram request, IPEndPoint remoteEP)
    {
        if (LookupBypassesBlocking || !BlockingAppliesTo(remoteEP.Address))
            return true;

        BlockingVerdict verdict = DecideCoreBlocking(request, remoteEP, countHit: true);
        return (verdict.Source is not null) && !verdict.Blocked;
    }

    /// <summary>The blocked answer for a request the blocking blocks, or null when it doesn't.</summary>
    private DnsDatagram? ProcessBlockedQuery(DnsDatagram request, IPEndPoint remoteEP)
    {
        BlockingVerdict verdict = DecideCoreBlocking(request, remoteEP, countHit: false);
        return verdict.Blocked ? CoreBlockedResponse(request, verdict) : null;
    }

    /// <summary>
    /// False when there is no core blocking, blocking is turned off, or the client is in the networks blocking never
    /// applies to.
    /// </summary>
    private bool BlockingAppliesTo(IPAddress client)
    {
        if ((Blocking is null) || !_enableBlocking)
            return false;

        if (_blockingBypassList is not null)
        {
            foreach (NetworkAddress network in _blockingBypassList)
            {
                if (network.Contains(client))
                    return false;
            }
        }

        return true;
    }

    /// <summary>
    /// What the core blocking says for a request's name and client. Nothing matches when blocking doesn't apply to
    /// the client or the request asks nothing.
    /// </summary>
    /// <param name="countHit">False when asking again about a query already decided once.</param>
    private BlockingVerdict DecideCoreBlocking(DnsDatagram request, IPEndPoint remoteEP, bool countHit)
    {
        IPAddress client = remoteEP.Address;
        if ((Blocking is not BlockingManager blocking) || (request.Question.Count == 0) || !BlockingAppliesTo(client))
            return BlockingVerdict.NoMatch;

        // The engine matches lower case names, and a client may send any case.
        string name = request.Question[0].Name;
        Span<char> lower = name.Length <= 255 ? stackalloc char[name.Length] : new char[name.Length];
        name.AsSpan().ToLowerInvariant(lower);

        return blocking.Decide(lower, client, countHit);
    }

    /// <summary>
    /// The answer for a name the core blocking blocked, in the style the blocking settings ask for: no such name, the
    /// unspecified addresses, or the custom addresses. A TXT query gets the reason when reports are on.
    /// </summary>
    private DnsDatagram CoreBlockedResponse(DnsDatagram request, BlockingVerdict verdict)
    {
        if (request.Tag is QueryTrace trace)
            trace.Blocked = verdict;

        DnsQuestionRecord question = request.Question[0];
        string by = verdict.Source == BlockingSource.Rule ? "rule=" : "list=" + verdict.ListId + "; entry=";
        string report = "source=porter; " + by + verdict.Rule;
        uint ttl = _blockingAnswerTtl;

        DnsSOARecordData soaData = _blockingSoaRecord;

        if (_allowTxtBlockingReport && (question.Type == DnsResourceRecordType.TXT))
        {
            DnsResourceRecord[] reason =
            [
                new(question.Name, DnsResourceRecordType.TXT, question.Class, ttl, new DnsTXTRecordData(report)),
            ];

            return Blocked(request, DnsResponseCode.NoError, reason, null, null);
        }

        EDnsOption[]? options = _allowTxtBlockingReport && (request.EDNS is not null)
            ?
            [
                new EDnsOption(
                    EDnsOptionCode.EXTENDED_DNS_ERROR,
                    new EDnsExtendedDnsErrorOptionData(EDnsExtendedDnsErrorCode.Blocked, report)
                ),
            ]
            : null;

        if (_blockingType == DnsServerBlockingType.NxDomain)
        {
            string parent = ZoneManagers.AuthZoneManager.GetParentZone(question.Name) ?? "";
            DnsResourceRecord[] parentSoa =
            [
                new(parent, DnsResourceRecordType.SOA, question.Class, ttl, soaData),
            ];

            return Blocked(request, DnsResponseCode.NxDomain, null, parentSoa, options);
        }

        bool custom = _blockingType == DnsServerBlockingType.CustomAddress;
        List<DnsResourceRecord> answer = [];
        if (question.Type == DnsResourceRecordType.A)
        {
            foreach (DnsARecordData address in custom ? _customBlockingARecords : _aRecords)
                answer.Add(new DnsResourceRecord(question.Name, question.Type, question.Class, ttl, address));
        }
        else if (question.Type == DnsResourceRecordType.AAAA)
        {
            foreach (DnsAAAARecordData address in custom ? _customBlockingAAAARecords : _aaaaRecords)
                answer.Add(new DnsResourceRecord(question.Name, question.Type, question.Class, ttl, address));
        }

        if (answer.Count > 0)
            return Blocked(request, DnsResponseCode.NoError, answer, null, options);

        // Another type, or an address family with no address to give: no data, with an SOA so the answer is cached.
        DnsResourceRecord[] soa = [new(question.Name, DnsResourceRecordType.SOA, question.Class, ttl, soaData)];
        return Blocked(request, DnsResponseCode.NoError, null, soa, options);
    }

    private DnsDatagram Blocked(
        DnsDatagram request,
        DnsResponseCode responseCode,
        IReadOnlyList<DnsResourceRecord>? answer,
        IReadOnlyList<DnsResourceRecord>? authority,
        EDnsOption[]? options
    ) =>
        new(
            request.Identifier,
            true,
            DnsOpcode.StandardQuery,
            false,
            false,
            request.RecursionDesired,
            true,
            false,
            false,
            responseCode,
            request.Question,
            answer,
            authority,
            null,
            request.EDNS is null ? ushort.MinValue : _udpPayloadSize,
            EDnsHeaderFlags.None,
            options
        )
        {
            Tag = DnsServerResponseType.Blocked,
        };
}
