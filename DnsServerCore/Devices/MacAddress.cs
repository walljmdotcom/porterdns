#nullable enable

using System;
using System.Globalization;

namespace DnsServerCore.Devices;

/// <summary>A 48-bit IEEE 802 MAC address, held in the low 48 bits of a <see cref="ulong"/>.</summary>
internal readonly record struct MacAddress
{
    private const ulong Mask = 0xFFFF_FFFF_FFFF;

    public MacAddress(ulong value)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(value, Mask);
        Value = value;
    }

    public ulong Value { get; }

    /// <summary>The U/L bit: set when the address was assigned locally rather than from an IEEE block.</summary>
    public bool IsLocallyAdministered => ((Value >> 40) & 0x02) != 0;

    /// <summary>The I/G bit: set for group (multicast and broadcast) addresses.</summary>
    public bool IsGroup => ((Value >> 40) & 0x01) != 0;

    /// <summary>The top <paramref name="bits"/> bits, as an IEEE assignment of that length is numbered.</summary>
    public ulong Prefix(int bits) => Value >> (48 - bits);

    public static MacAddress FromBytes(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length != 6)
            throw new ArgumentException("A MAC address is six bytes.", nameof(bytes));

        ulong value = 0;
        foreach (byte b in bytes)
            value = (value << 8) | b;

        return new MacAddress(value);
    }

    public byte[] ToBytes()
    {
        byte[] bytes = new byte[6];
        for (int i = 0; i < 6; i++)
            bytes[i] = (byte)(Value >> (40 - (i * 8)));

        return bytes;
    }

    /// <summary>
    /// Reads six hex pairs separated by colons or dashes, or twelve hex digits with no separator, in either case.
    /// </summary>
    public static bool TryParse(ReadOnlySpan<char> text, out MacAddress mac)
    {
        mac = default;
        ulong value = 0;

        if (text.Length == 12)
        {
            if (!ulong.TryParse(text, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out value))
                return false;

            mac = new MacAddress(value);
            return true;
        }

        if (text.Length != 17)
            return false;

        char separator = text[2];
        if (separator is not (':' or '-'))
            return false;

        for (int i = 0; i < 6; i++)
        {
            ReadOnlySpan<char> pair = text.Slice(i * 3, 2);
            if (!byte.TryParse(pair, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out byte octet))
                return false;

            if ((i < 5) && (text[(i * 3) + 2] != separator))
                return false;

            value = (value << 8) | octet;
        }

        mac = new MacAddress(value);
        return true;
    }

    /// <summary>Uppercase hex pairs separated by colons, as /api/v1 writes MACs.</summary>
    public override string ToString() =>
        string.Create(
            17,
            Value,
            static (span, value) =>
            {
                for (int i = 0; i < 6; i++)
                {
                    byte octet = (byte)(value >> (40 - (i * 8)));
                    span[i * 3] = HexDigit(octet >> 4);
                    span[(i * 3) + 1] = HexDigit(octet & 0x0F);
                    if (i < 5)
                        span[(i * 3) + 2] = ':';
                }
            }
        );

    private static char HexDigit(int nibble) => (char)(nibble < 10 ? '0' + nibble : 'A' + nibble - 10);
}
