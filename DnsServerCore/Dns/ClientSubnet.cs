#nullable enable

using System;
using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using TechnitiumLibrary.Net;

namespace DnsServerCore.Dns;

/// <summary>
/// A client address masked to a prefix length, made without allocating, for keying rate limit counts.
/// Two values are equal exactly when <see cref="NetworkAddress"/> would call the same address and prefix
/// equal: same family, prefix length, and masked address bits, and for an IPv6 /128 the same scope ID,
/// since only there does <see cref="NetworkAddress"/> keep the original address with its scope.
/// </summary>
internal readonly struct ClientSubnet : IEquatable<ClientSubnet>
{
    private readonly UInt128 _address;
    private readonly uint _scopeId;
    private readonly byte _prefixLength;
    private readonly bool _isIPv6;

    private ClientSubnet(UInt128 address, uint scopeId, byte prefixLength, bool isIPv6)
    {
        _address = address;
        _scopeId = scopeId;
        _prefixLength = prefixLength;
        _isIPv6 = isIPv6;
    }

    public AddressFamily AddressFamily => _isIPv6 ? AddressFamily.InterNetworkV6 : AddressFamily.InterNetwork;

    public byte PrefixLength => _prefixLength;

    /// <summary>
    /// <paramref name="address"/> masked to <paramref name="prefixLength"/>. An IPv4-mapped IPv6 address
    /// stays IPv6, as it does in <see cref="NetworkAddress"/>.
    /// </summary>
    public static ClientSubnet Create(IPAddress address, byte prefixLength)
    {
        Span<byte> bytes = stackalloc byte[16];

        switch (address.AddressFamily)
        {
            case AddressFamily.InterNetwork:
            {
                ArgumentOutOfRangeException.ThrowIfGreaterThan(prefixLength, (byte)32);

                address.TryWriteBytes(bytes, out _);
                uint bits = BinaryPrimitives.ReadUInt32BigEndian(bytes);
                uint mask = prefixLength == 0 ? 0 : uint.MaxValue << (32 - prefixLength);
                return new ClientSubnet(bits & mask, 0, prefixLength, false);
            }

            case AddressFamily.InterNetworkV6:
            {
                ArgumentOutOfRangeException.ThrowIfGreaterThan(prefixLength, (byte)128);

                address.TryWriteBytes(bytes, out _);
                UInt128 bits = BinaryPrimitives.ReadUInt128BigEndian(bytes);
                UInt128 mask = prefixLength == 0 ? UInt128.Zero : UInt128.MaxValue << (128 - prefixLength);
                uint scopeId = prefixLength == 128 ? (uint)address.ScopeId : 0;
                return new ClientSubnet(bits & mask, scopeId, prefixLength, true);
            }

            default:
                throw new NotSupportedException("AddressFamily not supported.");
        }
    }

    /// <summary>Allocates, so it is for logging and other work off the query path.</summary>
    public NetworkAddress ToNetworkAddress()
    {
        IPAddress address;

        if (_isIPv6)
        {
            byte[] bytes = new byte[16];
            BinaryPrimitives.WriteUInt128BigEndian(bytes, _address);
            address = new IPAddress(bytes, _scopeId);
        }
        else
        {
            byte[] bytes = new byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(bytes, (uint)_address);
            address = new IPAddress(bytes);
        }

        return new NetworkAddress(address, _prefixLength);
    }

    public bool Equals(ClientSubnet other) =>
        _address == other._address
        && _scopeId == other._scopeId
        && _prefixLength == other._prefixLength
        && _isIPv6 == other._isIPv6;

    public override bool Equals(object? obj) => obj is ClientSubnet other && Equals(other);

    public override int GetHashCode() => HashCode.Combine(_address, _scopeId, _prefixLength, _isIPv6);

    public override string ToString() => ToNetworkAddress().ToString();
}
