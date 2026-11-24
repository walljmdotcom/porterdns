#nullable enable

using System;
using System.Buffers.Text;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using DnsServerCore.ApplicationCommon;
using DnsServerCore.Dns;
using DnsServerCore.Dns.Applications;
using DnsServerCore.Dns.ResourceRecords;
using TechnitiumLibrary.Net.Dns;
using TechnitiumLibrary.Net.Dns.ResourceRecords;

namespace DnsServerCore.Api;

internal sealed record AddressRecordData(string? Address);

/// <param name="Glue">Addresses for a name server inside a delegated name, served with the referral.</param>
internal sealed record NsRecordData(string? NameServer, IReadOnlyList<string?>? Glue);

/// <summary>CNAME, DNAME, ANAME, and PTR: one domain name.</summary>
internal sealed record TargetRecordData(string? Target);

internal sealed record MxRecordData(long? Preference, string? Exchange);

/// <param name="Strings">The character strings. Text over 255 bytes is stored as several strings.</param>
internal sealed record TxtRecordData(IReadOnlyList<string?>? Strings);

internal sealed record RpRecordData(string? Mailbox, string? TxtDomain);

internal sealed record SrvRecordData(long? Priority, long? Weight, long? Port, string? Target);

internal sealed record NaptrRecordData(
    long? Order,
    long? Preference,
    string? Flags,
    string? Services,
    string? Regexp,
    string? Replacement
);

internal sealed record DsRecordData(long? KeyTag, string? Algorithm, string? DigestType, string? Digest);

internal sealed record SshfpRecordData(string? Algorithm, string? FingerprintType, string? Fingerprint);

/// <param name="AssociationData">Hex, or a PEM certificate to compute it from.</param>
internal sealed record TlsaRecordData(
    string? CertificateUsage,
    string? Selector,
    string? MatchingType,
    string? AssociationData
);

/// <param name="Params">Each key in presentation form (<c>alpn</c>, <c>key65333</c>) to its value.</param>
/// <param name="AutoIpv4Hint">Keeps ipv4hint equal to the target's A records in the zone.</param>
internal sealed record SvcbRecordData(
    long? Priority,
    string? Target,
    IReadOnlyDictionary<string, string?>? Params,
    bool? AutoIpv4Hint,
    bool? AutoIpv6Hint
);

internal sealed record UriRecordData(long? Priority, long? Weight, string? Uri);

internal sealed record CaaRecordData(long? Flags, string? Tag, string? Value);

internal sealed record HinfoRecordData(string? Cpu, string? Os);

/// <param name="ResponsiblePerson">An email address.</param>
/// <param name="SerialDateScheme">Primary and forwarder zones: the serial is the date and a counter.</param>
internal sealed record SoaRecordData(
    string? PrimaryNameServer,
    string? ResponsiblePerson,
    long? Serial,
    long? Refresh,
    long? Retry,
    long? Expire,
    long? Minimum,
    bool? SerialDateScheme
);

/// <param name="Protocol">udp, tcp, tls, https, or quic.</param>
/// <param name="Address">A name server address, or this-server.</param>
internal sealed record FwdRecordData(
    string? Protocol,
    string? Address,
    long? Priority,
    bool? DnssecValidation,
    ZoneProxyRequest? Proxy
);

/// <param name="Type">default (the server's proxy), none, http, or socks5.</param>
internal sealed record FwdProxyResponse(
    string Type,
    string? Address,
    int? Port,
    string? Username,
    bool PasswordSet
);

internal sealed record FwdRecordResponse(
    string Protocol,
    string Address,
    int Priority,
    bool DnssecValidation,
    FwdProxyResponse Proxy
);

/// <param name="Class">The app's record class, as GET /apps lists it.</param>
/// <param name="Data">The text the class reads, often JSON.</param>
internal sealed record AppRecordData(string? App, string? Class, string? Data);

/// <summary>A type without its own form: the record data in hex, as RFC 3597 writes it.</summary>
internal sealed record RdataHexRecordData(string? RdataHex);

internal sealed record DnskeyRecordData(int Flags, int Protocol, string Algorithm, string PublicKey, int KeyTag);

internal sealed record RrsigRecordData(
    string TypeCovered,
    string Algorithm,
    int Labels,
    uint OriginalTtl,
    DateTime SignedAt,
    DateTime ExpiresAt,
    int KeyTag,
    string Signer,
    string Signature
);

internal sealed record NsecRecordData(string Next, IReadOnlyList<string> Types);

internal sealed record Nsec3RecordData(
    string HashAlgorithm,
    int Flags,
    int Iterations,
    string Salt,
    string Next,
    IReadOnlyList<string> Types
);

internal sealed record Nsec3ParamRecordData(string HashAlgorithm, int Flags, int Iterations, string Salt);

/// <summary>Record data read from a request, with the record metadata some types carry.</summary>
/// <param name="Glue">NS: the glue addresses.</param>
/// <param name="SerialDateScheme">SOA: whether the serial follows the date.</param>
internal sealed record ParsedRecordData(
    DnsResourceRecordData Data,
    IReadOnlyList<IPAddress> Glue,
    bool AutoIpv4Hint,
    bool AutoIpv6Hint,
    bool? SerialDateScheme
);

/// <summary>
/// What a record's data is read against: the zone, the record's own name, the installed apps, and for a change,
/// the record it replaces.
/// </summary>
internal sealed record RecordDataContext(
    string ZoneName,
    string RecordName,
    DnsApplicationManager Apps,
    DnsResourceRecord? Existing
);

/// <summary>
/// Record data as /api/v1 writes and reads it: an object per type, named for the type's fields, and
/// <c>{ rdataHex }</c> for a type without its own form. Names in data are written in full, lowercase, without the
/// trailing dot, and the root as a lone dot.
/// </summary>
internal static class RecordDataCodec
{
    private const int MaxRdataBytes = ushort.MaxValue;

    public static JsonElement Write(DnsResourceRecord record)
    {
        object data = record.RDATA switch
        {
            DnsARecordData a => new AddressRecordData(a.Address.ToString()),
            DnsAAAARecordData aaaa => new AddressRecordData(aaaa.Address.ToString()),
            DnsNSRecordData ns => new NsRecordData(Name(ns.NameServer), GlueOf(record)),
            DnsCNAMERecordData cname => new TargetRecordData(Name(cname.Domain)),
            DnsDNAMERecordData dname => new TargetRecordData(Name(dname.Domain)),
            DnsANAMERecordData aname => new TargetRecordData(Name(aname.Domain)),
            DnsPTRRecordData ptr => new TargetRecordData(Name(ptr.Domain)),
            DnsMXRecordData mx => new MxRecordData(mx.Preference, Name(mx.Exchange)),
            DnsTXTRecordData txt => new TxtRecordData(
                [.. txt.CharacterStrings.Select(static text => Encoding.UTF8.GetString(text))]
            ),
            DnsRPRecordData rp => new RpRecordData(rp.Mailbox.Length == 0 ? "." : rp.Mailbox, Name(rp.TxtDomain)),
            DnsSRVRecordData srv => new SrvRecordData(srv.Priority, srv.Weight, srv.Port, Name(srv.Target)),
            DnsNAPTRRecordData naptr => new NaptrRecordData(
                naptr.Order,
                naptr.Preference,
                naptr.Flags,
                naptr.Services,
                naptr.Regexp,
                Name(naptr.Replacement)
            ),
            DnsDSRecordData ds => new DsRecordData(
                ds.KeyTag,
                EnumName(ds.Algorithm),
                EnumName(ds.DigestType),
                Convert.ToHexString(ds.Digest)
            ),
            DnsSSHFPRecordData sshfp => new SshfpRecordData(
                EnumName(sshfp.Algorithm),
                EnumName(sshfp.FingerprintType),
                Convert.ToHexString(sshfp.Fingerprint)
            ),
            DnsTLSARecordData tlsa => new TlsaRecordData(
                EnumName(tlsa.CertificateUsage),
                EnumName(tlsa.Selector),
                EnumName(tlsa.MatchingType),
                Convert.ToHexString(tlsa.CertificateAssociationData)
            ),
            DnsSVCBRecordData svcb => new SvcbRecordData(
                svcb.SvcPriority,
                Name(svcb.TargetName),
                ParamsOf(svcb),
                record.GetAuthSVCBRecordInfo().AutoIpv4Hint,
                record.GetAuthSVCBRecordInfo().AutoIpv6Hint
            ),
            DnsURIRecordData uri => new UriRecordData(uri.Priority, uri.Weight, uri.Uri.AbsoluteUri),
            DnsCAARecordData caa => new CaaRecordData(caa.Flags, caa.Tag, caa.Value),
            DnsHINFORecordData hinfo => new HinfoRecordData(hinfo.CPU, hinfo.OS),
            DnsSOARecordData soa => new SoaRecordData(
                Name(soa.PrimaryNameServer),
                soa.ResponsiblePerson,
                soa.Serial,
                soa.Refresh,
                soa.Retry,
                soa.Expire,
                soa.Minimum,
                record.GetAuthSOARecordInfo().UseSoaSerialDateScheme
            ),
            DnsForwarderRecordData fwd => DescribeForwarder(fwd),
            DnsApplicationRecordData app => new AppRecordData(app.AppName, app.ClassPath, app.Data),
            DnsDNSKEYRecordData dnskey => new DnskeyRecordData(
                (int)dnskey.Flags,
                dnskey.Protocol,
                EnumName(dnskey.Algorithm),
                dnskey.PublicKey.ToString(),
                dnskey.ComputedKeyTag
            ),
            DnsRRSIGRecordData rrsig => new RrsigRecordData(
                ApiDns.TypeName(rrsig.TypeCovered),
                EnumName(rrsig.Algorithm),
                rrsig.Labels,
                rrsig.OriginalTtl,
                DateTime.UnixEpoch.AddSeconds(rrsig.SignatureInception),
                DateTime.UnixEpoch.AddSeconds(rrsig.SignatureExpiration),
                rrsig.KeyTag,
                Name(rrsig.SignersName),
                Convert.ToBase64String(rrsig.Signature)
            ),
            DnsNSECRecordData nsec => new NsecRecordData(Name(nsec.NextDomainName), TypeNames(nsec.Types)),
            DnsNSEC3RecordData nsec3 => new Nsec3RecordData(
                EnumName(nsec3.HashAlgorithm),
                (int)nsec3.Flags,
                nsec3.Iterations,
                Convert.ToHexString(nsec3.Salt),
                nsec3.NextHashedOwnerName.ToLowerInvariant(),
                TypeNames(nsec3.Types)
            ),
            DnsNSEC3PARAMRecordData param => new Nsec3ParamRecordData(
                EnumName(param.HashAlgorithm),
                (int)param.Flags,
                param.Iterations,
                Convert.ToHexString(param.Salt)
            ),
            _ => new RdataHexRecordData(Convert.ToHexString(WireData(record.RDATA))),
        };

        JsonTypeInfo typeInfo = ApiJson.Options.GetTypeInfo(data.GetType());
        return JsonSerializer.SerializeToElement(data, typeInfo);
    }

    /// <summary>Reads a record's data for <paramref name="type"/>, adding what is wrong to errors.</summary>
    /// <returns>The data, or null when a field is wrong.</returns>
    public static ParsedRecordData? Read(
        DnsResourceRecordType type,
        JsonElement? data,
        RecordDataContext context,
        FieldErrors errors
    )
    {
        if (data is not JsonElement element)
        {
            errors.Add("data", FieldErrors.Required);
            return null;
        }

        if (element.ValueKind != JsonValueKind.Object)
        {
            errors.Add("data", "Must be an object of the type's fields.");
            return null;
        }

        RecordDataReader reader = new(context, errors);
        ParsedRecordData? parsed;
        try
        {
            parsed = reader.Read(type, element);
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or NotSupportedException
            or DnsClientException or InvalidDataException or OverflowException or JsonException
            or CryptographicException)
        {
            // The library refused data the checks above let through, or data built from fields already refused.
            if (!errors.Any)
                errors.Add("data", "The record data isn't valid for " + ApiDns.TypeName(type) + ".");

            return null;
        }

        if ((parsed is null) || errors.Any)
            return null;

        if (WireLength(parsed.Data) > MaxRdataBytes)
        {
            errors.Add("data", "The record data is longer than 65,535 bytes.");
            return null;
        }

        return parsed;
    }

    /// <summary>The record data as it goes on the wire, without its length.</summary>
    public static byte[] WireData(DnsResourceRecordData data)
    {
        using MemoryStream stream = new();
        data.WriteTo(stream);
        return stream.GetBuffer().AsSpan(2, (int)stream.Length - 2).ToArray();
    }

    /// <summary>A name as data fields write it: lowercase, and the root as a lone dot.</summary>
    internal static string Name(string name) => name.Length == 0 ? "." : name.ToLowerInvariant();

    /// <summary>An enum value's mnemonic, with the dashes the C# name can't hold (<c>PKIX-TA</c>).</summary>
    internal static string EnumName<T>(T value)
        where T : struct, Enum =>
        value.ToString().Replace('_', '-');

    /// <summary>Reads a mnemonic in any case, with dashes or underscores, or a number.</summary>
    internal static bool TryParseEnum<T>(string? text, out T value)
        where T : struct, Enum
    {
        value = default;
        string trimmed = text?.Trim() ?? "";
        if ((trimmed.Length == 0) || trimmed.Contains(',') || (trimmed[0] == '-') || (trimmed[0] == '+'))
            return false;

        return Enum.TryParse(trimmed.Replace('-', '_'), ignoreCase: true, out value);
    }

    private static int WireLength(DnsResourceRecordData data)
    {
        using MemoryStream stream = new();
        try
        {
            data.WriteTo(stream);
        }
        catch (OverflowException)
        {
            return int.MaxValue;
        }

        return (int)stream.Length - 2;
    }

    private static IReadOnlyList<string?> GlueOf(DnsResourceRecord record)
    {
        IReadOnlyList<DnsResourceRecord>? glue = record.GetAuthNSRecordInfo().GlueRecords;
        if (glue is null)
            return [];

        List<string?> addresses = new(glue.Count);
        foreach (DnsResourceRecord address in glue)
        {
            switch (address.RDATA)
            {
                case DnsARecordData a:
                    addresses.Add(a.Address.ToString());
                    break;

                case DnsAAAARecordData aaaa:
                    addresses.Add(aaaa.Address.ToString());
                    break;
            }
        }

        return addresses;
    }

    private static Dictionary<string, string?> ParamsOf(DnsSVCBRecordData svcb)
    {
        Dictionary<string, string?> values = new(svcb.SvcParams.Count, StringComparer.Ordinal);
        foreach (KeyValuePair<DnsSvcParamKey, DnsSvcParamValue> param in svcb.SvcParams)
        {
            values[SvcParamName(param.Key)] =
                param.Key == DnsSvcParamKey.No_Default_ALPN ? "" : param.Value.ToString() ?? "";
        }

        return values;
    }

    /// <summary>A key in presentation form: its name, or <c>key</c> and its number.</summary>
    internal static string SvcParamName(DnsSvcParamKey key) =>
        Enum.IsDefined(key) && (key != DnsSvcParamKey.InvalidKey)
            ? key.ToString().ToLowerInvariant().Replace('_', '-')
            : "key" + ((ushort)key).ToString(CultureInfo.InvariantCulture);

    private static FwdRecordResponse DescribeForwarder(DnsForwarderRecordData fwd)
    {
        bool hasProxy = fwd.ProxyType is DnsForwarderRecordProxyType.Http or DnsForwarderRecordProxyType.Socks5;

        return new FwdRecordResponse(
            ZoneRecordEndpoints.ProtocolName(fwd.Protocol),
            fwd.Forwarder,
            fwd.Priority,
            fwd.DnssecValidation,
            new FwdProxyResponse(
                fwd.ProxyType switch
                {
                    DnsForwarderRecordProxyType.NoProxy => "none",
                    DnsForwarderRecordProxyType.Http => "http",
                    DnsForwarderRecordProxyType.Socks5 => "socks5",
                    _ => "default",
                },
                hasProxy ? fwd.ProxyAddress : null,
                hasProxy ? fwd.ProxyPort : null,
                hasProxy && !string.IsNullOrEmpty(fwd.ProxyUsername) ? fwd.ProxyUsername : null,
                hasProxy && !string.IsNullOrEmpty(fwd.ProxyPassword)
            )
        );
    }

    private static List<string> TypeNames(IReadOnlyList<DnsResourceRecordType> types) =>
        [.. types.Select(ApiDns.TypeName)];
}

/// <summary>Reads one record's data, each type's fields checked with errors under <c>data.{field}</c>.</summary>
internal sealed class RecordDataReader
{
    private const int MaxTextBytes = 255;

    private static readonly IReadOnlyList<IPAddress> NoGlue = [];

    private readonly RecordDataContext _context;
    private readonly FieldErrors _errors;

    public RecordDataReader(RecordDataContext context, FieldErrors errors)
    {
        _context = context;
        _errors = errors;
    }

    public ParsedRecordData? Read(DnsResourceRecordType type, JsonElement data)
    {
        switch (type)
        {
            case DnsResourceRecordType.A:
            case DnsResourceRecordType.AAAA:
                return Fields<AddressRecordData>(data) is AddressRecordData address ? ReadAddress(type, address) : null;

            case DnsResourceRecordType.NS:
                return Fields<NsRecordData>(data) is NsRecordData ns ? ReadNameServer(ns) : null;

            case DnsResourceRecordType.CNAME:
            case DnsResourceRecordType.DNAME:
            case DnsResourceRecordType.ANAME:
            case DnsResourceRecordType.PTR:
                return Fields<TargetRecordData>(data) is TargetRecordData target ? ReadTarget(type, target) : null;

            case DnsResourceRecordType.MX:
                return Fields<MxRecordData>(data) is MxRecordData mx
                    ? Plain(new DnsMXRecordData(
                        UInt16(mx.Preference, "preference"),
                        Name(mx.Exchange, "exchange", true)
                    ))
                    : null;

            case DnsResourceRecordType.TXT:
                return Fields<TxtRecordData>(data) is TxtRecordData txt ? ReadText(txt) : null;

            case DnsResourceRecordType.RP:
                return Fields<RpRecordData>(data) is RpRecordData rp
                    ? Plain(new DnsRPRecordData(
                        Mailbox(rp.Mailbox, "mailbox", true),
                        Name(rp.TxtDomain, "txtDomain", true)
                    ))
                    : null;

            case DnsResourceRecordType.SRV:
                return Fields<SrvRecordData>(data) is SrvRecordData srv
                    ? Plain(new DnsSRVRecordData(
                        UInt16(srv.Priority, "priority"),
                        UInt16(srv.Weight, "weight"),
                        UInt16(srv.Port, "port"),
                        Name(srv.Target, "target", true)
                    ))
                    : null;

            case DnsResourceRecordType.NAPTR:
                return Fields<NaptrRecordData>(data) is NaptrRecordData naptr
                    ? Plain(new DnsNAPTRRecordData(
                        UInt16(naptr.Order, "order"),
                        UInt16(naptr.Preference, "preference"),
                        Text(naptr.Flags, "flags"),
                        Text(naptr.Services, "services"),
                        Text(naptr.Regexp, "regexp"),
                        Name(naptr.Replacement, "replacement", true)
                    ))
                    : null;

            case DnsResourceRecordType.DS:
                return Fields<DsRecordData>(data) is DsRecordData ds ? ReadDelegationSigner(ds) : null;

            case DnsResourceRecordType.SSHFP:
                return Fields<SshfpRecordData>(data) is SshfpRecordData sshfp ? ReadSshFingerprint(sshfp) : null;

            case DnsResourceRecordType.TLSA:
                return Fields<TlsaRecordData>(data) is TlsaRecordData tlsa ? ReadTlsa(tlsa) : null;

            case DnsResourceRecordType.SVCB:
            case DnsResourceRecordType.HTTPS:
                return Fields<SvcbRecordData>(data) is SvcbRecordData svcb ? ReadService(svcb) : null;

            case DnsResourceRecordType.URI:
                return Fields<UriRecordData>(data) is UriRecordData uri ? ReadUri(uri) : null;

            case DnsResourceRecordType.CAA:
                return Fields<CaaRecordData>(data) is CaaRecordData caa ? ReadCaa(caa) : null;

            case DnsResourceRecordType.HINFO:
                return Fields<HinfoRecordData>(data) is HinfoRecordData hinfo
                    ? Plain(new DnsHINFORecordData(Text(hinfo.Cpu, "cpu"), Text(hinfo.Os, "os")))
                    : null;

            case DnsResourceRecordType.SOA:
                return Fields<SoaRecordData>(data) is SoaRecordData soa ? ReadSoa(soa) : null;

            case DnsResourceRecordType.FWD:
                return Fields<FwdRecordData>(data) is FwdRecordData fwd ? ReadForwarder(fwd) : null;

            case DnsResourceRecordType.APP:
                return Fields<AppRecordData>(data) is AppRecordData app ? ReadApp(app) : null;

            default:
                return Fields<RdataHexRecordData>(data) is RdataHexRecordData hex ? ReadHex(type, hex) : null;
        }
    }

    private ParsedRecordData? ReadAddress(DnsResourceRecordType type, AddressRecordData data)
    {
        bool v4 = type == DnsResourceRecordType.A;
        string text = data.Address?.Trim() ?? "";
        if (text.Length == 0)
        {
            Add("address", FieldErrors.Required);
            return null;
        }

        AddressFamily family = v4 ? AddressFamily.InterNetwork : AddressFamily.InterNetworkV6;
        if (!IPAddress.TryParse(text, out IPAddress? address) || (address.AddressFamily != family)
            || (!v4 && (address.ScopeId != 0)))
        {
            Add(
                "address",
                v4 ? "Enter an IPv4 address, such as 192.168.1.10." : "Enter an IPv6 address, such as fd00::10."
            );
            return null;
        }

        return Plain(v4 ? new DnsARecordData(address) : new DnsAAAARecordData(address));
    }

    private ParsedRecordData? ReadNameServer(NsRecordData data)
    {
        string nameServer = Name(data.NameServer, "nameServer", false);
        List<IPAddress> glue = [];

        if ((data.Glue is { Count: > 0 } addresses) && (nameServer.Length > 0))
        {
            bool apex = _context.RecordName.Equals(_context.ZoneName, StringComparison.OrdinalIgnoreCase);
            if (apex && IsInside(nameServer, _context.ZoneName))
            {
                Add("glue", "The zone's own name servers take no glue. Add their A or AAAA records instead.");
                return null;
            }

            if (addresses.Count > FieldErrors.MaxListLength)
            {
                Add("glue", "List at most 255 addresses.");
                return null;
            }

            foreach (string? text in addresses)
            {
                string trimmed = text?.Trim() ?? "";
                if (IPAddress.TryParse(trimmed, out IPAddress? address)
                    && ((address.AddressFamily == AddressFamily.InterNetwork) || (address.ScopeId == 0)))
                    glue.Add(address);
                else
                    Add("glue", "'" + FieldErrors.Shorten(trimmed) + "' isn't an IP address.");
            }
        }

        return new ParsedRecordData(new DnsNSRecordData(nameServer), glue, false, false, null);
    }

    private ParsedRecordData? ReadTarget(DnsResourceRecordType type, TargetRecordData data)
    {
        string target = Name(data.Target, "target", false);
        if (target.Length == 0)
            return null;

        string own = _context.RecordName;
        switch (type)
        {
            case DnsResourceRecordType.CNAME:
                if (target.Equals(own, StringComparison.OrdinalIgnoreCase))
                {
                    Add("target", "A CNAME can't point at its own name.");
                    return null;
                }

                return Plain(new DnsCNAMERecordData(target));

            case DnsResourceRecordType.DNAME:
                if (target.Equals(own, StringComparison.OrdinalIgnoreCase) || IsInside(target, own))
                {
                    Add("target", "A DNAME can't point at its own name or a name below it.");
                    return null;
                }

                return Plain(new DnsDNAMERecordData(target));

            case DnsResourceRecordType.ANAME:
                return Plain(new DnsANAMERecordData(target));

            default:
                return Plain(new DnsPTRRecordData(target));
        }
    }

    private ParsedRecordData? ReadText(TxtRecordData data)
    {
        if (data.Strings is not { Count: > 0 } strings)
        {
            Add("strings", "Enter at least one string.");
            return null;
        }

        List<ArraySegment<byte>> characterStrings = [];
        foreach (string? text in strings)
        {
            if (text is null)
            {
                Add("strings", "Remove the null entry.");
                return null;
            }

            Split(Encoding.UTF8.GetBytes(text), characterStrings);
        }

        return Plain(new DnsTXTRecordData(characterStrings));
    }

    /// <summary>Cuts text into character strings of at most 255 bytes, never inside a UTF-8 character.</summary>
    private static void Split(byte[] bytes, List<ArraySegment<byte>> strings)
    {
        if (bytes.Length == 0)
        {
            strings.Add(ArraySegment<byte>.Empty);
            return;
        }

        int start = 0;
        while (start < bytes.Length)
        {
            int end = Math.Min(start + MaxTextBytes, bytes.Length);
            while ((end < bytes.Length) && (end > start + 1) && ((bytes[end] & 0xC0) == 0x80))
                end--;

            strings.Add(new ArraySegment<byte>(bytes, start, end - start));
            start = end;
        }
    }

    private ParsedRecordData? ReadDelegationSigner(DsRecordData data)
    {
        ushort keyTag = UInt16(data.KeyTag, "keyTag");
        DnssecAlgorithm algorithm = Mnemonic<DnssecAlgorithm>(data.Algorithm, "algorithm", "ECDSAP256SHA256");
        DnssecDigestType digestType = Mnemonic<DnssecDigestType>(data.DigestType, "digestType", "SHA256");
        byte[]? digest = Hex(data.Digest, "digest");

        int? expected = digestType switch
        {
            DnssecDigestType.SHA1 => 20,
            DnssecDigestType.SHA256 or DnssecDigestType.GOST_R_34_11_94 => 32,
            DnssecDigestType.SHA384 => 48,
            _ => null,
        };

        if ((expected is null) && !_errors.Has("data.digestType"))
            Add("digestType", "Must be SHA1, SHA256, GOST-R-34-11-94, or SHA384.");
        else if ((digest is not null) && (expected is int length) && (digest.Length != length))
            Add("digest", "A " + RecordDataCodec.EnumName(digestType) + " digest is " + length + " bytes.");

        if (_errors.Any || (digest is null))
            return null;

        return Plain(new DnsDSRecordData(keyTag, algorithm, digestType, digest));
    }

    private ParsedRecordData? ReadSshFingerprint(SshfpRecordData data)
    {
        DnsSSHFPAlgorithm algorithm = Mnemonic<DnsSSHFPAlgorithm>(data.Algorithm, "algorithm", "Ed25519");
        DnsSSHFPFingerprintType fingerprintType =
            Mnemonic<DnsSSHFPFingerprintType>(data.FingerprintType, "fingerprintType", "SHA256");
        byte[]? fingerprint = Hex(data.Fingerprint, "fingerprint");

        int? expected = fingerprintType switch
        {
            DnsSSHFPFingerprintType.SHA1 => 20,
            DnsSSHFPFingerprintType.SHA256 => 32,
            _ => null,
        };

        if ((expected is null) && !_errors.Has("data.fingerprintType"))
            Add("fingerprintType", "Must be SHA1 or SHA256.");
        else if ((fingerprint is not null) && (expected is int length) && (fingerprint.Length != length))
            Add("fingerprint", "A " + fingerprintType + " fingerprint is " + length + " bytes.");

        if (_errors.Any || (fingerprint is null))
            return null;

        return Plain(new DnsSSHFPRecordData(algorithm, fingerprintType, fingerprint));
    }

    private ParsedRecordData? ReadTlsa(TlsaRecordData data)
    {
        DnsTLSACertificateUsage usage =
            Mnemonic<DnsTLSACertificateUsage>(data.CertificateUsage, "certificateUsage", "DANE-EE");
        DnsTLSASelector selector = Mnemonic<DnsTLSASelector>(data.Selector, "selector", "SPKI");
        DnsTLSAMatchingType matching = Mnemonic<DnsTLSAMatchingType>(data.MatchingType, "matchingType", "SHA2-256");

        int? expected = matching switch
        {
            DnsTLSAMatchingType.Full => null,
            DnsTLSAMatchingType.SHA2_256 => 32,
            DnsTLSAMatchingType.SHA2_512 => 64,
            _ => -1,
        };

        if ((expected == -1) && !_errors.Has("data.matchingType"))
            Add("matchingType", "Must be Full, SHA2-256, or SHA2-512.");

        string text = data.AssociationData?.Trim() ?? "";
        if (text.Length == 0)
        {
            Add("associationData", FieldErrors.Required);
            return null;
        }

        if (_errors.Any)
            return null;

        if (text.StartsWith("-----BEGIN", StringComparison.Ordinal))
        {
            try
            {
                return Plain(new DnsTLSARecordData(usage, selector, matching, text));
            }
            catch (CryptographicException)
            {
                Add("associationData", "The PEM text isn't a certificate.");
                return null;
            }
        }

        byte[]? association = Hex(text, "associationData");
        if (association is null)
            return null;

        if ((expected is int length) && (association.Length != length))
        {
            Add("associationData", "A " + RecordDataCodec.EnumName(matching) + " hash is " + length + " bytes.");
            return null;
        }

        return Plain(new DnsTLSARecordData(usage, selector, matching, association));
    }

    private ParsedRecordData? ReadService(SvcbRecordData data)
    {
        ushort priority = UInt16(data.Priority, "priority");
        string target = Name(data.Target, "target", true);
        bool autoIpv4 = data.AutoIpv4Hint ?? false;
        bool autoIpv6 = data.AutoIpv6Hint ?? false;
        Dictionary<DnsSvcParamKey, DnsSvcParamValue> svcParams = [];

        IReadOnlyDictionary<string, string?> given = data.Params ?? new Dictionary<string, string?>();
        if ((data.Priority == 0) && ((given.Count > 0) || autoIpv4 || autoIpv6))
            Add("params", "An alias-mode record, with priority 0, takes no params or automatic hints.");

        foreach (KeyValuePair<string, string?> param in given)
        {
            string field = "params." + param.Key;
            if (!TryParseParamKey(param.Key, out DnsSvcParamKey key))
            {
                Add(field, "Not a param key. Use a name such as alpn, or key and a number, such as key65333.");
                continue;
            }

            if (svcParams.ContainsKey(key))
            {
                Add(field, "This key is given twice.");
                continue;
            }

            string value = param.Value ?? "";
            if ((key == DnsSvcParamKey.No_Default_ALPN) != (value.Length == 0))
            {
                Add(
                    field,
                    key == DnsSvcParamKey.No_Default_ALPN ? "Takes no value. Send an empty string." : "Enter a value."
                );
                continue;
            }

            try
            {
                svcParams[key] = DnsSvcParamValue.Parse(key, value);
            }
            catch (Exception ex) when (ex is FormatException or ArgumentException or OverflowException
                or NotSupportedException or InvalidDataException)
            {
                Add(field, "'" + FieldErrors.Shorten(value) + "' isn't a value this key takes.");
            }
        }

        if (_errors.Any)
            return null;

        DnsSVCBRecordData service = new(priority, target, svcParams);
        return new ParsedRecordData(service, NoGlue, autoIpv4, autoIpv6, null);
    }

    private static bool TryParseParamKey(string text, out DnsSvcParamKey key)
    {
        key = DnsSvcParamKey.InvalidKey;
        if (text.StartsWith("key", StringComparison.Ordinal))
        {
            if (!ushort.TryParse(text.AsSpan(3), NumberStyles.None, CultureInfo.InvariantCulture, out ushort number)
                || (number == (ushort)DnsSvcParamKey.InvalidKey))
            {
                return false;
            }

            key = (DnsSvcParamKey)number;
            return true;
        }

        foreach (DnsSvcParamKey known in Enum.GetValues<DnsSvcParamKey>())
        {
            if ((known != DnsSvcParamKey.InvalidKey) && (RecordDataCodec.SvcParamName(known) == text))
            {
                key = known;
                return true;
            }
        }

        return false;
    }

    private ParsedRecordData? ReadUri(UriRecordData data)
    {
        ushort priority = UInt16(data.Priority, "priority");
        ushort weight = UInt16(data.Weight, "weight");
        string text = data.Uri?.Trim() ?? "";

        if (!Uri.TryCreate(text, UriKind.Absolute, out Uri? uri))
        {
            Add("uri", text.Length == 0 ? FieldErrors.Required : "Enter an absolute URI, such as https://home.test/.");
            return null;
        }

        return _errors.Any ? null : Plain(new DnsURIRecordData(priority, weight, uri));
    }

    private ParsedRecordData? ReadCaa(CaaRecordData data)
    {
        byte flags = (byte)_errors.Number(data.Flags, "data.flags", 0, byte.MaxValue);
        string tag = data.Tag?.Trim() ?? "";
        if ((tag.Length is 0 or > MaxTextBytes) || !tag.All(char.IsAsciiLetterOrDigit))
            Add("tag", tag.Length == 0 ? FieldErrors.Required : "Use letters and digits, such as issue or iodef.");

        if (data.Value is null)
            Add("value", FieldErrors.Required);

        return _errors.Any ? null : Plain(new DnsCAARecordData(flags, tag, data.Value ?? ""));
    }

    private ParsedRecordData? ReadSoa(SoaRecordData data)
    {
        string primary = Name(data.PrimaryNameServer, "primaryNameServer", false);
        string responsible = Mailbox(data.ResponsiblePerson, "responsiblePerson", false);

        uint serial = (uint)_errors.Number(data.Serial, "data.serial", 0, uint.MaxValue);
        uint refresh = Seconds(data.Refresh, "refresh");
        uint retry = Seconds(data.Retry, "retry");
        uint expire = Seconds(data.Expire, "expire");
        uint minimum = Seconds(data.Minimum, "minimum");

        if (!_errors.Has("data.retry") && !_errors.Has("data.refresh") && (retry > refresh))
            Add("retry", "Can't be more than refresh.");

        if (!_errors.Has("data.refresh") && !_errors.Has("data.expire") && (refresh > expire))
            Add("refresh", "Can't be more than expire.");

        if (_errors.Any)
            return null;

        return new ParsedRecordData(
            new DnsSOARecordData(primary, responsible, serial, refresh, retry, expire, minimum),
            NoGlue,
            false,
            false,
            data.SerialDateScheme
        );
    }

    private ParsedRecordData? ReadForwarder(FwdRecordData data)
    {
        byte priority = (byte)_errors.Number(data.Priority ?? 0, "data.priority", 0, byte.MaxValue);
        DnsForwarderRecordData? forwarder = ZoneEndpoints.ReadForwarder(
            new ZoneForwarderRequest(data.Protocol, data.Address, data.DnssecValidation, data.Proxy),
            "data",
            priority,
            _context.Existing?.RDATA as DnsForwarderRecordData,
            _errors
        );

        return forwarder is null ? null : Plain(forwarder);
    }

    private ParsedRecordData? ReadApp(AppRecordData data)
    {
        string appName = data.App?.Trim() ?? "";
        string classPath = data.Class?.Trim() ?? "";

        // The server makes Auto PTR's answers itself, so its records need no app, and name one only out of habit.
        if (classPath == AutoPtrAnswers.ClassPath)
        {
            string autoPtrData = data.Data ?? "";
            if (AutoPtrAnswers.DataProblem(autoPtrData) is string problem)
            {
                Add("data", problem);
                return null;
            }

            string named = appName.Length == 0 ? AutoPtrAnswers.AppName : appName;
            return Plain(new DnsApplicationRecordData(named, classPath, autoPtrData));
        }

        DnsApplication? application = null;
        if (appName.Length == 0)
            Add("app", FieldErrors.Required);
        else if (!_context.Apps.Applications.TryGetValue(appName, out application))
            Add("app", "No app named '" + FieldErrors.Shorten(appName) + "' is installed.");

        if (classPath.Length == 0)
        {
            Add("class", FieldErrors.Required);
        }
        else if ((application is not null)
            && (!application.DnsApplications.TryGetValue(classPath, out IDnsApplication? handler)
                || (handler is not IDnsAppRecordRequestHandler)))
        {
            Add("class", "'" + FieldErrors.Shorten(classPath) + "' isn't a record class of this app.");
        }

        string text = data.Data ?? "";
        if (_errors.Any)
            return null;

        try
        {
            return Plain(new DnsApplicationRecordData(appName, classPath, text));
        }
        catch (JsonException)
        {
            Add("data", "Starts like JSON but isn't valid JSON.");
            return null;
        }
    }

    private ParsedRecordData? ReadHex(DnsResourceRecordType type, RdataHexRecordData data)
    {
        byte[]? rdata = Hex(data.RdataHex, "rdataHex", allowEmpty: true);
        if (rdata is null)
            return null;

        try
        {
            return Plain(DnsResourceRecord.ReadRecordDataFrom(type, rdata));
        }
        catch (Exception ex) when (ex is EndOfStreamException or InvalidDataException or ArgumentException
            or FormatException or NotSupportedException or OverflowException or IOException or DnsClientException)
        {
            Add("rdataHex", "Isn't valid record data for " + ApiDns.TypeName(type) + ".");
            return null;
        }
    }

    private static ParsedRecordData Plain(DnsResourceRecordData data) => new(data, NoGlue, false, false, null);

    /// <summary>The data object as the type's fields, or null with an error when a field has the wrong kind.</summary>
    private T? Fields<T>(JsonElement data)
        where T : class
    {
        try
        {
            return data.Deserialize(ApiJson.TypeInfo<T>());
        }
        catch (JsonException ex)
        {
            string path = ex.Path is string jsonPath && jsonPath.StartsWith("$.", StringComparison.Ordinal)
                ? "data." + jsonPath[2..]
                : "data";
            _errors.Add(path, "Has the wrong kind of value for this field.");
            return null;
        }
    }

    private void Add(string field, string message) => _errors.Add("data." + field, message);

    private ushort UInt16(long? value, string field) =>
        (ushort)_errors.Number(value, "data." + field, 0, ushort.MaxValue);

    private uint Seconds(long? value, string field) => _errors.Ttl(value, "data." + field);

    /// <summary>Text of at most 255 bytes; absent is empty.</summary>
    private string Text(string? value, string field)
    {
        string text = value ?? "";
        if (Encoding.UTF8.GetByteCount(text) > MaxTextBytes)
            Add(field, "Must be at most 255 bytes.");

        return text;
    }

    /// <summary>A domain name in full; the root, written as a dot, only where <paramref name="root"/> allows.</summary>
    private string Name(string? value, string field, bool root)
    {
        string text = value?.Trim() ?? "";
        if (text.Length == 0)
        {
            Add(field, FieldErrors.Required);
            return "";
        }

        if (text == ".")
        {
            if (!root)
                Add(field, "Enter a domain name, not the root.");

            return "";
        }

        if (!ApiDomainName.TryNormalize(text, out string name) || (name.Length == 0))
        {
            Add(field, "Enter a domain name, such as host.example.com.");
            return "";
        }

        return name;
    }

    /// <summary>An email address, as SOA and RP records hold one; none, written as a dot, where allowed.</summary>
    private string Mailbox(string? value, string field, bool none)
    {
        string text = value?.Trim() ?? "";
        if (text.Length == 0)
        {
            Add(field, FieldErrors.Required);
            return "";
        }

        if (none && (text == "."))
            return "";

        if ((Encoding.UTF8.GetByteCount(text) > MaxTextBytes)
            || !System.Net.Mail.MailAddress.TryCreate(text, out System.Net.Mail.MailAddress? mail)
            || (mail.DisplayName.Length != 0) || !ApiDomainName.TryNormalize(mail.Host, out _))
        {
            Add(field, "Enter an email address, such as hostadmin@home.");
            return "";
        }

        return text;
    }

    private T Mnemonic<T>(string? value, string field, string example)
        where T : struct, Enum
    {
        if (RecordDataCodec.TryParseEnum(value, out T parsed))
            return parsed;

        Add(
            field,
            string.IsNullOrWhiteSpace(value) ? FieldErrors.Required : "Not a known value, such as " + example + "."
        );
        return default;
    }

    /// <summary>Hex digits, with colons or spaces between bytes allowed.</summary>
    private byte[]? Hex(string? value, string field, bool allowEmpty = false)
    {
        string text = (value ?? "")
            .Replace(":", "", StringComparison.Ordinal)
            .Replace(" ", "", StringComparison.Ordinal);
        if ((text.Length == 0) && !allowEmpty)
        {
            Add(field, FieldErrors.Required);
            return null;
        }

        if ((text.Length % 2 != 0) || !text.All(char.IsAsciiHexDigit))
        {
            Add(field, "Enter hex digits, two for each byte.");
            return null;
        }

        return Convert.FromHexString(text);
    }

    private static bool IsInside(string name, string parent) =>
        (parent.Length == 0) || name.EndsWith("." + parent, StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// A record's place in a zone: its name, type, and a digest of its data. An /api/v1 record ID is this, encoded, and
/// so is a records page's cursor, since pages run in this order.
/// </summary>
internal readonly record struct RecordKey(string Name, DnsResourceRecordType Type, ReadOnlyMemory<byte> Digest)
{
    private const byte Version = 1;
    private const int DigestBytes = 16;

    public static RecordKey Of(DnsResourceRecord record) =>
        new(record.Name.ToLowerInvariant(), record.Type, DigestOf(record.RDATA));

    public static byte[] DigestOf(DnsResourceRecordData data) =>
        SHA256.HashData(RecordDataCodec.WireData(data))[..DigestBytes];

    public string Encode()
    {
        byte[] name = Encoding.ASCII.GetBytes(Name);
        byte[] bytes = new byte[2 + name.Length + 2 + DigestBytes];
        bytes[0] = Version;
        bytes[1] = (byte)name.Length;
        name.CopyTo(bytes, 2);
        bytes[2 + name.Length] = (byte)((ushort)Type >> 8);
        bytes[3 + name.Length] = (byte)Type;
        Digest.Span.CopyTo(bytes.AsSpan(4 + name.Length));
        return Base64Url.EncodeToString(bytes);
    }

    public static bool TryDecode(string text, out RecordKey key)
    {
        key = default;
        byte[] bytes;
        try
        {
            bytes = Base64Url.DecodeFromChars(text);
        }
        catch (FormatException)
        {
            return false;
        }

        if ((bytes.Length < 2 + 2 + DigestBytes) || (bytes[0] != Version)
            || (bytes.Length != 2 + bytes[1] + 2 + DigestBytes))
        {
            return false;
        }

        int length = bytes[1];
        string name = Encoding.ASCII.GetString(bytes, 2, length);
        if (!DnsClient.IsDomainNameValid(name))
            return false;

        DnsResourceRecordType type = (DnsResourceRecordType)((bytes[2 + length] << 8) | bytes[3 + length]);
        key = new RecordKey(name, type, bytes.AsMemory(4 + length, DigestBytes));
        return true;
    }

    public bool Matches(DnsResourceRecord record) =>
        (record.Type == Type) && record.Name.Equals(Name, StringComparison.OrdinalIgnoreCase)
        && DigestOf(record.RDATA).AsSpan().SequenceEqual(Digest.Span);

    /// <summary>DNSSEC's canonical name order, then type, then digest.</summary>
    public static int Compare(RecordKey x, RecordKey y)
    {
        int value = DnsNSECRecordData.CanonicalComparison(x.Name, y.Name);
        if (value != 0)
            return value;

        value = x.Type.CompareTo(y.Type);
        return value != 0 ? value : x.Digest.Span.SequenceCompareTo(y.Digest.Span);
    }
}
