#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Quic;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using DnsServerCore.ApplicationCommon;
using DnsServerCore.Auth;
using DnsServerCore.Dns;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using TechnitiumLibrary.Net;
using TechnitiumLibrary.Net.Dns;
using TechnitiumLibrary.Net.Dns.EDnsOptions;
using TechnitiumLibrary.Net.Dns.ResourceRecords;

namespace DnsServerCore.Api;

internal enum LookupProtocol
{
    Udp,
    Tcp,
    Tls,
    Https,
    Quic,
}

internal enum LookupDnssecStatus
{
    Disabled,
    Secure,
    Insecure,
    Bogus,
    Indeterminate,
}

internal enum LookupSource
{
    Blocked,
    Local,
    Cache,
    Forwarder,
    Root,
}

/// <param name="Data">The record data in zone-file form.</param>
internal sealed record LookupRecordResponse(string Name, string Type, string Class, uint Ttl, string Data);

/// <param name="Detail">Said for people. Null until blocking can name the list or rule that matched.</param>
internal sealed record LookupHowResponse(LookupSource Source, string? Detail);

/// <param name="Name">The name asked about, normalized; an address asked for PTR becomes its reverse name.</param>
/// <param name="Flags">The header flags that were set, as dig names them: qr, aa, tc, rd, ra, ad, cd.</param>
/// <param name="Server">
/// <c>this</c> or <c>thisUnblocked</c>, or the server asked in the engine's format with the address it was reached at.
/// </param>
/// <param name="How">How this server came by the answer; null for another server.</param>
/// <param name="Additional">The additional section without the OPT record, which <paramref name="Text"/> shows.</param>
/// <param name="Text">The whole response as dig prints it.</param>
internal sealed record LookupResponse(
    string Name,
    string Type,
    string Class,
    string Rcode,
    IReadOnlyList<string> Flags,
    long ElapsedMs,
    string Server,
    LookupProtocol Protocol,
    LookupDnssecStatus DnssecStatus,
    LookupHowResponse? How,
    IReadOnlyList<LookupRecordResponse> Answer,
    IReadOnlyList<LookupRecordResponse> Authority,
    IReadOnlyList<LookupRecordResponse> Additional,
    string Text
);

/// <summary>
/// The DNS client under /api/v1/lookup, in the dnsClient section. Asking this server needs view; asking any other
/// needs modify, since Porter then sends a query to an address the caller chose.
/// </summary>
internal sealed class LookupEndpoints
{
    public const string ThisServer = "this";
    public const string ThisServerUnblocked = "thisUnblocked";

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
    private const int Retries = 1;

    private readonly IApiHost _host;

    private LookupEndpoints(IApiHost host)
    {
        _host = host;
    }

    public static void Map(RouteGroupBuilder api, IApiHost host)
    {
        LookupEndpoints endpoints = new(host);
        api.MapGet("/lookup", endpoints.LookupAsync).RequireSection(PermissionSection.DnsClient);
    }

    private async Task<IResult> LookupAsync(HttpContext context, CancellationToken cancellationToken)
    {
        IQueryCollection query = context.Request.Query;
        if (ApiQuery.Single(query, "device") is not null)
            return ApiProblem.BadRequest("Asking as a device arrives with the device registry.");

        Dictionary<string, string[]> errors = new(StringComparer.Ordinal);
        LookupQuestion? question = ReadQuestion(query, errors);
        string server = ApiQuery.Single(query, "server") ?? ThisServer;
        LookupProtocol protocol = ReadProtocol(ApiQuery.Single(query, "protocol"), errors);
        bool dnssec = ReadBoolean(query, "dnssec", errors);
        NetworkAddress? ecs = ReadClientSubnet(ApiQuery.Single(query, "ecs"), errors);

        bool thisServer = server is ThisServer or ThisServerUnblocked;
        if (thisServer && protocol is not (LookupProtocol.Udp or LookupProtocol.Tcp))
            errors["protocol"] = ["Ask this server over UDP or TCP. For encrypted DNS, give its address."];

        if (!thisServer && dnssec && (protocol == LookupProtocol.Https))
            errors["dnssec"] = ["Porter can't validate DNSSEC over HTTPS. Turn it off or pick another protocol."];

        if ((errors.Count > 0) || (question is null))
            return ApiProblem.ValidationFailed(errors);

        UserSession caller = ApiCaller.Require(context);
        if (!thisServer && !_host.AuthManager.IsPermitted(PermissionSection.DnsClient, caller, PermissionFlag.Modify))
            return ApiProblem.Forbidden(PermissionSection.DnsClient, PermissionFlag.Modify);

        LookupRequest request = new(question, protocol, dnssec, ecs);
        return thisServer
            ? await AskThisServerAsync(context, request, server == ThisServerUnblocked, cancellationToken)
            : await AskServerAsync(server, request, cancellationToken);
    }

    private async Task<IResult> AskThisServerAsync(
        HttpContext context,
        LookupRequest lookup,
        bool bypassBlocking,
        CancellationToken cancellationToken
    )
    {
        DnsServer dns = _host.DnsServer;
        DnsDatagram request = lookup.ToRequest(RandomIdentifier());
        DnsTransportProtocol transport = lookup.Protocol == LookupProtocol.Tcp
            ? DnsTransportProtocol.Tcp
            : DnsTransportProtocol.Udp;

        Stopwatch elapsed = Stopwatch.StartNew();
        DnsDatagram? response;
        try
        {
            response = await dns.LookupAsync(
                request,
                _host.GetClientEndPoint(context),
                transport,
                bypassBlocking,
                Timeout,
                cancellationToken
            );
        }
        catch (TimeoutException)
        {
            return ApiProblem.LookupFailed("This server didn't answer within " + Timeout.TotalSeconds + " seconds.");
        }

        elapsed.Stop();
        if (response is null)
            return ApiProblem.LookupFailed("This server dropped the query.");

        LookupDnssecStatus status = !lookup.Dnssec
            ? LookupDnssecStatus.Disabled
            : response.AuthenticData
                ? LookupDnssecStatus.Secure
                : dns.DnssecValidation ? LookupDnssecStatus.Insecure : LookupDnssecStatus.Disabled;

        string label = bypassBlocking ? ThisServerUnblocked : ThisServer;
        string serverText = "this server" + (bypassBlocking ? ", bypassing blocking" : "");
        return ApiJson.Ok(
            Describe(lookup, response, elapsed.ElapsedMilliseconds, label, serverText, status, HowOf(response, dns))
        );
    }

    private async Task<IResult> AskServerAsync(string text, LookupRequest lookup, CancellationToken cancellationToken)
    {
        LookupTarget target = await LookupTarget.ResolveAsync(
            text,
            ToTransport(lookup.Protocol),
            _host,
            cancellationToken
        );

        Stopwatch elapsed = Stopwatch.StartNew();
        DnsDatagram response;
        LookupDnssecStatus? failedStatus = null;
        try
        {
            if (lookup.Protocol == LookupProtocol.Https)
            {
                Uri url = target.Server.DoHEndPoint ?? throw new InvalidOperationException("A DoH target has no URL.");
                DnsDatagram request = lookup.ToRequest(0);
                response = await DohQuery.SendAsync(url, target.EndPoint, request, Timeout, cancellationToken);
            }
            else
            {
                response = await AskWithClientAsync(target.Server, lookup, cancellationToken);
            }
        }
        catch (DnsClientResponseDnssecValidationException ex)
        {
            DnsClientResponseDnssecValidationException innermost =
                ex.InnerException as DnsClientResponseDnssecValidationException ?? ex;
            response = innermost.Response;
            failedStatus = LookupDnssecStatus.Bogus;
        }
        catch (Exception ex) when (FailureTitle(ex, cancellationToken) is string title)
        {
            return ApiProblem.LookupFailed(title);
        }

        elapsed.Stop();
        LookupDnssecStatus status = failedStatus
            ?? (lookup.Dnssec ? StatusOfRecords(response) : LookupDnssecStatus.Disabled);

        string label = target.Server.ToString();
        return ApiJson.Ok(Describe(lookup, response, elapsed.ElapsedMilliseconds, label, label, status, null));
    }

    private async Task<DnsDatagram> AskWithClientAsync(
        NameServerAddress server,
        LookupRequest lookup,
        CancellationToken cancellationToken
    )
    {
        DnsServer dns = _host.DnsServer;
        DnsClient client = new(server)
        {
            Proxy = null,
            IPv6Mode = dns.IPv6Mode,
            RandomizeName = false,
            Retries = Retries,
            Timeout = (int)Timeout.TotalMilliseconds,
            UdpPayloadSize = dns.UdpPayloadSize,
            DnssecValidation = lookup.Dnssec,
            EDnsClientSubnet = lookup.ClientSubnet,
        };

        if (lookup.Dnssec)
            dns.AuthZoneManager.LoadTrustAnchorsTo(client, lookup.Question.Name, lookup.Question.Type);

        DnsQuestionRecord question = new(lookup.Question.Name, lookup.Question.Type, lookup.Question.Class);
        return await client.ResolveAsync(question, cancellationToken);
    }

    /// <summary>
    /// What to tell the caller when asking failed, in words of our own; null for an exception that isn't the
    /// server's doing, which then reaches the 500 handler.
    /// </summary>
    private static string? FailureTitle(Exception exception, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
            return null;

        for (Exception? ex = exception; ex is not null; ex = ex.InnerException)
        {
            switch (ex)
            {
                case DohQueryException doh:
                    return doh.Message;

                case AuthenticationException:
                    return "The server's TLS certificate wasn't accepted.";

                case SocketException socket when socket.SocketErrorCode == SocketError.ConnectionRefused:
                    return "The server refused the connection.";

                case SocketException:
                    return "The server couldn't be reached.";

                case QuicException:
                    return "The QUIC connection to the server failed.";
            }
        }

        return exception switch
        {
            TimeoutException or OperationCanceledException or DnsClientNoResponseException =>
                "The server didn't answer within " + Timeout.TotalSeconds + " seconds.",
            HttpRequestException => "The HTTPS request to the server failed.",
            DnsClientException or IOException => "The server's answer couldn't be used.",
            _ => null,
        };
    }

    private static LookupResponse Describe(
        LookupRequest lookup,
        DnsDatagram response,
        long elapsedMs,
        string server,
        string serverText,
        LookupDnssecStatus status,
        LookupHowResponse? how
    )
    {
        List<LookupRecordResponse> additional = new(response.Additional.Count);
        foreach (DnsResourceRecord record in response.Additional)
        {
            if (record.Type != DnsResourceRecordType.OPT)
                additional.Add(RecordOf(record));
        }

        return new LookupResponse(
            lookup.Question.Name,
            ApiDns.TypeName(lookup.Question.Type),
            ApiDns.ClassName(lookup.Question.Class),
            ApiDns.RcodeName(response.RCODE),
            FlagsOf(response),
            elapsedMs,
            server,
            lookup.Protocol,
            status,
            how,
            RecordsOf(response.Answer),
            RecordsOf(response.Authority),
            additional,
            DigText(lookup, response, elapsedMs, serverText)
        );
    }

    private static List<LookupRecordResponse> RecordsOf(IReadOnlyList<DnsResourceRecord> records)
    {
        List<LookupRecordResponse> items = new(records.Count);
        foreach (DnsResourceRecord record in records)
            items.Add(RecordOf(record));

        return items;
    }

    private static LookupRecordResponse RecordOf(DnsResourceRecord record) =>
        new(
            record.Name.ToLowerInvariant(),
            ApiDns.TypeName(record.Type),
            ApiDns.ClassName(record.Class),
            record.TTL,
            ApiDns.DataText(record.RDATA)
        );

    private static List<string> FlagsOf(DnsDatagram response)
    {
        List<string> flags = new(7);
        if (response.IsResponse)
            flags.Add("qr");
        if (response.AuthoritativeAnswer)
            flags.Add("aa");
        if (response.Truncation)
            flags.Add("tc");
        if (response.RecursionDesired)
            flags.Add("rd");
        if (response.RecursionAvailable)
            flags.Add("ra");
        if (response.AuthenticData)
            flags.Add("ad");
        if (response.CheckingDisabled)
            flags.Add("cd");

        return flags;
    }

    /// <summary>
    /// How this server came by its answer, from the response type the engine tags it with; an untagged response was
    /// resolved, as the statistics count it. Conditional forwarder zones answer as resolved too, so with no global
    /// forwarders they show as from the root.
    /// </summary>
    private static LookupHowResponse? HowOf(DnsDatagram response, DnsServer dns)
    {
        DnsServerResponseType type = response.Tag is DnsServerResponseType tag ? tag : DnsServerResponseType.Recursive;
        bool answered = response.RCODE is DnsResponseCode.NoError or DnsResponseCode.NxDomain
            or DnsResponseCode.YXDomain;

        return type switch
        {
            DnsServerResponseType.Authoritative when answered => new LookupHowResponse(LookupSource.Local, null),
            DnsServerResponseType.Cached => new LookupHowResponse(LookupSource.Cache, null),
            DnsServerResponseType.Recursive => new LookupHowResponse(
                dns.Forwarders is { Count: > 0 } ? LookupSource.Forwarder : LookupSource.Root,
                null
            ),
            DnsServerResponseType.Blocked => new LookupHowResponse(LookupSource.Blocked, null),
            DnsServerResponseType.UpstreamBlocked or DnsServerResponseType.UpstreamBlockedCached =>
                new LookupHowResponse(LookupSource.Blocked, "The server it was forwarded to blocked it."),
            _ => null,
        };
    }

    /// <summary>
    /// The response's own DNSSEC status after the client validated it: the weakest status among the answer's
    /// records, or the authority's when the answer is empty.
    /// </summary>
    private static LookupDnssecStatus StatusOfRecords(DnsDatagram response)
    {
        IReadOnlyList<DnsResourceRecord> records = response.Answer.Count > 0 ? response.Answer : response.Authority;
        LookupDnssecStatus status = response.AuthenticData ? LookupDnssecStatus.Secure : LookupDnssecStatus.Insecure;
        if (records.Count == 0)
            return status;

        status = LookupDnssecStatus.Secure;
        foreach (DnsResourceRecord record in records)
        {
            LookupDnssecStatus recordStatus = record.DnssecStatus switch
            {
                DnssecStatus.Secure => LookupDnssecStatus.Secure,
                DnssecStatus.Bogus => LookupDnssecStatus.Bogus,
                DnssecStatus.Indeterminate => LookupDnssecStatus.Indeterminate,
                _ => LookupDnssecStatus.Insecure,
            };

            if (Weakness(recordStatus) > Weakness(status))
                status = recordStatus;
        }

        return status;
    }

    private static int Weakness(LookupDnssecStatus status) =>
        status switch
        {
            LookupDnssecStatus.Secure => 0,
            LookupDnssecStatus.Insecure => 1,
            LookupDnssecStatus.Indeterminate => 2,
            LookupDnssecStatus.Bogus => 3,
            _ => 1,
        };

    private static string DigText(LookupRequest lookup, DnsDatagram response, long elapsedMs, string serverText)
    {
        StringBuilder text = new();
        text.Append(";; ->>HEADER<<- opcode: QUERY, status: ").Append(DigStatus(response.RCODE))
            .Append(", id: ").Append(response.Identifier).Append('\n');
        text.Append(";; flags: ").AppendJoin(' ', FlagsOf(response))
            .Append("; QUERY: ").Append(response.Question.Count)
            .Append(", ANSWER: ").Append(response.Answer.Count)
            .Append(", AUTHORITY: ").Append(response.Authority.Count)
            .Append(", ADDITIONAL: ").Append(response.Additional.Count).Append('\n');

        if (response.EDNS is DnsDatagramEdns edns)
        {
            text.Append("\n;; OPT PSEUDOSECTION:\n; EDNS: version: ").Append(edns.Version)
                .Append(", flags:").Append(edns.Flags.HasFlag(EDnsHeaderFlags.DNSSEC_OK) ? " do" : "")
                .Append("; udp: ").Append(edns.UdpPayloadSize).Append('\n');

            foreach (EDnsOption option in edns.Options)
                text.Append("; ").Append(option.Code).Append(": ").Append(option.Data).Append('\n');
        }

        text.Append("\n;; QUESTION SECTION:\n");
        foreach (DnsQuestionRecord question in response.Question)
        {
            text.Append(';').Append(ApiDns.AbsoluteName(question.Name)).Append('\t')
                .Append(ApiDns.ClassName(question.Class)).Append('\t')
                .Append(ApiDns.TypeName(question.Type)).Append('\n');
        }

        AppendSection(text, "ANSWER", response.Answer);
        AppendSection(text, "AUTHORITY", response.Authority);
        AppendSection(text, "ADDITIONAL", response.Additional);

        text.Append("\n;; Query time: ").Append(elapsedMs).Append(" msec\n;; SERVER: ").Append(serverText)
            .Append(" (").Append(lookup.Protocol.ToString().ToUpperInvariant()).Append(")\n");

        return text.ToString();
    }

    private static void AppendSection(StringBuilder text, string title, IReadOnlyList<DnsResourceRecord> records)
    {
        bool any = false;
        foreach (DnsResourceRecord record in records)
        {
            if (record.Type == DnsResourceRecordType.OPT)
                continue;

            if (!any)
            {
                text.Append("\n;; ").Append(title).Append(" SECTION:\n");
                any = true;
            }

            text.Append(ApiDns.AbsoluteName(record.Name)).Append('\t')
                .Append(record.TTL.ToString(CultureInfo.InvariantCulture)).Append('\t')
                .Append(ApiDns.ClassName(record.Class)).Append('\t')
                .Append(ApiDns.TypeName(record.Type)).Append('\t')
                .Append(ApiDns.DataText(record.RDATA)).Append('\n');
        }
    }

    private static string DigStatus(DnsResponseCode rcode) =>
        rcode switch
        {
            DnsResponseCode.NoError => "NOERROR",
            DnsResponseCode.FormatError => "FORMERR",
            DnsResponseCode.ServerFailure => "SERVFAIL",
            DnsResponseCode.NxDomain => "NXDOMAIN",
            DnsResponseCode.NotImplemented => "NOTIMP",
            DnsResponseCode.Refused => "REFUSED",
            _ => ApiDns.RcodeName(rcode).ToUpperInvariant(),
        };

    private static LookupQuestion? ReadQuestion(IQueryCollection query, Dictionary<string, string[]> errors)
    {
        DnsResourceRecordType type = DnsResourceRecordType.A;
        if (ApiQuery.Single(query, "type") is string typeText)
        {
            if (!ApiDns.TryParseType(typeText.Trim(), out type))
                errors["type"] = ["Not a record type."];
            else if (IsMetaType(type))
                errors["type"] = [ApiDns.TypeName(type) + " can't be looked up here."];
        }

        DnsClass @class = DnsClass.IN;
        if (ApiQuery.Single(query, "class") is string classText)
        {
            @class = classText.Trim().ToUpperInvariant() switch
            {
                "IN" => DnsClass.IN,
                "CH" => DnsClass.CH,
                "HS" => DnsClass.HS,
                "ANY" => DnsClass.ANY,
                _ => DnsClass.Unknown,
            };

            if (@class == DnsClass.Unknown)
                errors["class"] = ["Pick IN, CH, HS, or ANY."];
        }

        string nameText = ApiQuery.Single(query, "name")?.Trim() ?? "";
        if (nameText.Length == 0)
        {
            errors["name"] = ["Enter a name."];
            return null;
        }

        string name;
        if ((type == DnsResourceRecordType.PTR) && IPAddress.TryParse(nameText, out IPAddress? address))
            name = address.GetReverseDomain();
        else if (!ApiDomainName.TryNormalize(nameText, out name))
        {
            errors["name"] = ["Not a domain name."];
            return null;
        }

        return new LookupQuestion(name, type, @class);
    }

    /// <summary>Types that ask for a transfer, sign a message, or carry options, so name no record set.</summary>
    private static bool IsMetaType(DnsResourceRecordType type) =>
        type is DnsResourceRecordType.OPT or DnsResourceRecordType.TKEY or DnsResourceRecordType.TSIG
            or DnsResourceRecordType.IXFR or DnsResourceRecordType.AXFR or DnsResourceRecordType.MAILA
            or DnsResourceRecordType.MAILB or DnsResourceRecordType.CHILD_NS;

    private static LookupProtocol ReadProtocol(string? text, Dictionary<string, string[]> errors)
    {
        switch (text)
        {
            case null or "udp":
                return LookupProtocol.Udp;
            case "tcp":
                return LookupProtocol.Tcp;
            case "tls":
                return LookupProtocol.Tls;
            case "https":
                return LookupProtocol.Https;
            case "quic":
                return LookupProtocol.Quic;
            default:
                errors["protocol"] = ["Pick udp, tcp, tls, https, or quic."];
                return LookupProtocol.Udp;
        }
    }

    private static bool ReadBoolean(IQueryCollection query, string name, Dictionary<string, string[]> errors)
    {
        switch (ApiQuery.Single(query, name))
        {
            case null or "false":
                return false;
            case "true":
                return true;
            default:
                errors[name] = ["Must be true or false."];
                return false;
        }
    }

    private static NetworkAddress? ReadClientSubnet(string? text, Dictionary<string, string[]> errors)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;

        if (NetworkAddress.TryParse(text.Trim(), out NetworkAddress subnet))
            return subnet;

        errors["ecs"] = ["Give a network such as 192.168.1.0/24."];
        return null;
    }

    private static DnsTransportProtocol ToTransport(LookupProtocol protocol) =>
        protocol switch
        {
            LookupProtocol.Udp => DnsTransportProtocol.Udp,
            LookupProtocol.Tcp => DnsTransportProtocol.Tcp,
            LookupProtocol.Tls => DnsTransportProtocol.Tls,
            LookupProtocol.Https => DnsTransportProtocol.Https,
            LookupProtocol.Quic => DnsTransportProtocol.Quic,
            _ => throw new ArgumentOutOfRangeException(nameof(protocol), protocol, "Not a lookup protocol."),
        };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ushort RandomIdentifier() => (ushort)Random.Shared.Next(1, ushort.MaxValue + 1);

    private sealed record LookupQuestion(string Name, DnsResourceRecordType Type, DnsClass Class);

    private sealed record LookupRequest(
        LookupQuestion Question,
        LookupProtocol Protocol,
        bool Dnssec,
        NetworkAddress? ClientSubnet
    )
    {
        /// <summary>A recursive query with EDNS, the DO bit when DNSSEC was asked for, and the client subnet.</summary>
        public DnsDatagram ToRequest(ushort identifier) =>
            new(
                identifier,
                false,
                DnsOpcode.StandardQuery,
                false,
                false,
                true,
                false,
                false,
                false,
                DnsResponseCode.NoError,
                [new DnsQuestionRecord(Question.Name, Question.Type, Question.Class)],
                null,
                null,
                null,
                DnsDatagram.EDNS_DEFAULT_UDP_PAYLOAD_SIZE,
                Dnssec ? EDnsHeaderFlags.DNSSEC_OK : EDnsHeaderFlags.None,
                ClientSubnet is null ? null : EDnsClientSubnetOptionData.GetEDnsClientSubnetOption(ClientSubnet)
            );
    }
}
