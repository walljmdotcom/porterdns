#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using DnsServerCore.ApplicationCommon;
using DnsServerCore.Dns.ZoneManagers;
using DnsServerCore.Dns.Zones;
using TechnitiumLibrary.Net;
using TechnitiumLibrary.Net.Dns;
using TechnitiumLibrary.Net.Dns.ResourceRecords;

namespace DnsServerCore.Dns;

/// <summary>
/// Made-up PTR answers for a reverse zone, which upstream had as the Auto PTR app. An APP record in the zone whose
/// class is <see cref="ClassPath"/> turns it on for the names under the record, and its data says how a name is
/// made from the address: <c>prefix</c>, the address's parts joined by <c>ipSeparator</c>, then <c>suffix</c>. The
/// server answers these itself whatever app the record names and whether or not that app is installed, so a zone
/// that upstream wrote keeps answering.
/// </summary>
internal sealed class AutoPtrAnswers : IDnsAppRecordRequestHandler
{
    /// <summary>The class an APP record names to ask for these answers.</summary>
    public const string ClassPath = "AutoPtr.App";

    /// <summary>The app name a record gets when none is given, as upstream's app was called.</summary>
    public const string AppName = "Auto PTR";

    private static readonly JsonDocumentOptions ParseOptions = new() { CommentHandling = JsonCommentHandling.Skip };

    private readonly AuthZoneManager _zones;

    public AutoPtrAnswers(AuthZoneManager zones)
    {
        _zones = zones;
    }

    public string ApplicationRecordDataTemplate =>
        """
        {
          "prefix": "",
          "suffix": ".example.com",
          "ipSeparator": "-"
        }
        """;

    /// <summary>Why the record data can't be used, or null when it can.</summary>
    public static string? DataProblem(string data)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(data, ParseOptions);
            return document.RootElement.ValueKind == JsonValueKind.Object
                ? null
                : "Must be a JSON object with prefix, suffix, and ipSeparator.";
        }
        catch (JsonException)
        {
            return "Must be a JSON object with prefix, suffix, and ipSeparator.";
        }
    }

    /// <returns>
    /// The PTR answer, a no-data answer for another type, or null when the name is the record's own or isn't an
    /// address in reverse, which the caller answers as a name with nothing at it.
    /// </returns>
    public Task<DnsDatagram?> ProcessRequestAsync(
        DnsDatagram request,
        IPEndPoint remoteEP,
        DnsTransportProtocol protocol,
        bool isRecursionAllowed,
        string zoneName,
        string appRecordName,
        uint appRecordTtl,
        string appRecordData
    )
    {
        DnsQuestionRecord question = request.Question[0];
        string name = question.Name;
        if (name.Length == appRecordName.Length)
            return Task.FromResult<DnsDatagram?>(null);

        if (question.Type != DnsResourceRecordType.PTR)
        {
            IReadOnlyList<DnsResourceRecord> soa = _zones.FindAuthZoneInfo(zoneName)?.ApexZone
                .GetRecords(DnsResourceRecordType.SOA) ?? [];
            return Task.FromResult<DnsDatagram?>(Answer(request, isRecursionAllowed, null, soa));
        }

        if (!IPAddressExtensions.TryParseReverseDomain(name.ToLowerInvariant(), out IPAddress? address))
            return Task.FromResult<DnsDatagram?>(null);

        string? target = TargetOf(address, appRecordData);
        if (target is null)
            return Task.FromResult<DnsDatagram?>(null);

        DnsResourceRecord[] answer =
        [
            new(name, DnsResourceRecordType.PTR, DnsClass.IN, appRecordTtl, new DnsPTRRecordData(target)),
        ];
        return Task.FromResult<DnsDatagram?>(Answer(request, isRecursionAllowed, answer, null));
    }

    /// <summary>
    /// The name an address answers with: an IPv4 address's four numbers, or an IPv6 address's eight groups of four
    /// hex digits, joined by the separator, between the prefix and the suffix. Null for another kind of address.
    /// </summary>
    internal static string? TargetOf(IPAddress address, string recordData)
    {
        using JsonDocument document = JsonDocument.Parse(recordData, ParseOptions);
        JsonElement data = document.RootElement;

        string separator = Text(data, "ipSeparator");
        byte[] bytes = address.GetAddressBytes();
        StringBuilder target = new(Text(data, "prefix"));

        switch (address.AddressFamily)
        {
            case AddressFamily.InterNetwork:
                for (int i = 0; i < bytes.Length; i++)
                {
                    if (i > 0)
                        target.Append(separator);

                    target.Append(bytes[i].ToString(CultureInfo.InvariantCulture));
                }

                break;

            case AddressFamily.InterNetworkV6:
                for (int i = 0; i < bytes.Length; i += 2)
                {
                    if (i > 0)
                        target.Append(separator);

                    target.Append(bytes[i].ToString("x2", CultureInfo.InvariantCulture))
                        .Append(bytes[i + 1].ToString("x2", CultureInfo.InvariantCulture));
                }

                break;

            default:
                return null;
        }

        return target.Append(Text(data, "suffix")).ToString();
    }

    private static string Text(JsonElement data, string property) =>
        data.TryGetProperty(property, out JsonElement value) && (value.ValueKind != JsonValueKind.Null)
            ? value.ToString()
            : "";

    private static DnsDatagram Answer(
        DnsDatagram request,
        bool isRecursionAllowed,
        IReadOnlyList<DnsResourceRecord>? answer,
        IReadOnlyList<DnsResourceRecord>? authority
    ) =>
        new(
            request.Identifier,
            true,
            DnsOpcode.StandardQuery,
            true,
            false,
            request.RecursionDesired,
            isRecursionAllowed,
            false,
            false,
            DnsResponseCode.NoError,
            request.Question,
            answer,
            authority
        );
}
