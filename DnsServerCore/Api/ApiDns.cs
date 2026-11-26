#nullable enable

using System;
using System.Globalization;
using System.IO;
using System.Text.Json;
using TechnitiumLibrary.Net.Dns;
using TechnitiumLibrary.Net.Dns.ResourceRecords;

namespace DnsServerCore.Api;

/// <summary>DNS record types, classes, answer codes, and record data as /api/v1 writes and reads them.</summary>
internal static class ApiDns
{
    private const string TypePrefix = "TYPE";
    private const string ClassPrefix = "CLASS";

    /// <summary>The type's mnemonic, or <c>TYPE65280</c> for one without, as in RFC 3597.</summary>
    /// <remarks><see cref="Enum.GetName{TEnum}(TEnum)"/> rather than <c>ToString</c>, which boxes: the query history
    /// writes this for every answer record.</remarks>
    public static string TypeName(DnsResourceRecordType type) =>
        (type != DnsResourceRecordType.Unknown) && (Enum.GetName(type) is string name)
            ? name
            : TypePrefix + ((ushort)type).ToString(CultureInfo.InvariantCulture);

    /// <summary>The class's mnemonic, or <c>CLASS42</c> for one without, as in RFC 3597.</summary>
    public static string ClassName(DnsClass @class) =>
        Enum.IsDefined(@class) && (@class != DnsClass.Unknown)
            ? @class.ToString()
            : ClassPrefix + ((ushort)@class).ToString(CultureInfo.InvariantCulture);

    /// <summary>The answer code in lowerCamel (<c>nxDomain</c>), or <c>rcode12</c> for one without a name.</summary>
    public static string RcodeName(DnsResponseCode rcode) =>
        Enum.IsDefined(rcode)
            ? JsonNamingPolicy.CamelCase.ConvertName(rcode.ToString())
            : "rcode" + ((ushort)rcode).ToString(CultureInfo.InvariantCulture);

    /// <summary>Reads a type mnemonic in any case, or <c>TYPE</c> followed by its number.</summary>
    public static bool TryParseType(string text, out DnsResourceRecordType type)
    {
        type = DnsResourceRecordType.Unknown;
        if (text.StartsWith(TypePrefix, StringComparison.OrdinalIgnoreCase))
        {
            ReadOnlySpan<char> digits = text.AsSpan(TypePrefix.Length);
            if (ushort.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out ushort n))
            {
                type = (DnsResourceRecordType)n;
                return n != 0;
            }
        }

        // Enum.TryParse also takes numbers and comma lists, which aren't mnemonics.
        if ((text.Length == 0) || !char.IsAsciiLetter(text[0]) || text.Contains(','))
            return false;

        return Enum.TryParse(text, ignoreCase: true, out type) && (type != DnsResourceRecordType.Unknown);
    }

    /// <summary>The record's data in zone-file form, with names written in full and ending in a dot.</summary>
    public static string DataText(DnsResourceRecordData data)
    {
        try
        {
            return data.ToString();
        }
        catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException)
        {
            // Data the library can't write as text goes out in RFC 3597's generic form.
            using MemoryStream stream = new();
            data.WriteTo(stream);
            byte[] bytes = stream.ToArray();
            ReadOnlySpan<byte> rdata = bytes.AsSpan(Math.Min(2, bytes.Length));
            return @"\# " + rdata.Length.ToString(CultureInfo.InvariantCulture)
                + (rdata.Length > 0 ? " " + Convert.ToHexStringLower(rdata) : "");
        }
    }

    /// <summary>A name as a zone file writes it: in full with a trailing dot, so the root is a lone dot.</summary>
    public static string AbsoluteName(string name) => name + ".";
}
