using System;
using System.IO;
using TechnitiumLibrary.Net.Dns;
using TechnitiumLibrary.Net.Dns.ResourceRecords;
using Xunit;

namespace DnsServerCore.Tests;

/// <summary>
/// Reading a resource record from the wire: RDATA whose structure doesn't fill exactly RDLENGTH bytes is refused,
/// and an empty RDATA, which dynamic update sends for typed records, is read as empty.
/// </summary>
public sealed class RecordWireTests
{
    private static readonly byte[] Address = [192, 0, 2, 1];

    // An MX record's RDATA: preference 10, then mail.example as uncompressed labels.
    private static readonly byte[] Mx =
        [0, 10, 4, (byte)'m', (byte)'a', (byte)'i', (byte)'l', 7, (byte)'e', (byte)'x', (byte)'a', (byte)'m', (byte)'p', (byte)'l', (byte)'e', 0];

    // The record type, the RDLENGTH it claims, and the RDATA bytes that follow.
    public static TheoryData<DnsResourceRecordType, int, byte[]> Mismatched => new()
    {
        { DnsResourceRecordType.A, 5, [.. Address, 0] },
        { DnsResourceRecordType.A, 3, Address },
        { DnsResourceRecordType.A, 1, Address },
        { DnsResourceRecordType.MX, Mx.Length + 1, [.. Mx, 0] },
        { DnsResourceRecordType.MX, Mx.Length - 1, Mx },
        { DnsResourceRecordType.MX, 2, Mx },
    };

    [Theory]
    [MemberData(nameof(Mismatched))]
    public void RdataThatDoesntFillRdlength_IsRefused(DnsResourceRecordType type, int rdLength, byte[] rdata)
    {
        using MemoryStream wire = new(Record(type, rdLength, rdata));

        Assert.Throws<DnsClientException>(() => new DnsResourceRecord(wire));
    }

    [Fact]
    public void AnARecordOfItsLength_IsRead()
    {
        using MemoryStream wire = new(Record(DnsResourceRecordType.A, Address.Length, Address));

        DnsResourceRecord record = new(wire);

        Assert.Equal("192.0.2.1", record.RDATA.ToString());
        Assert.Equal(wire.Length, wire.Position);
    }

    [Fact]
    public void AnMxRecordOfItsLength_IsRead()
    {
        using MemoryStream wire = new(Record(DnsResourceRecordType.MX, Mx.Length, Mx));

        DnsResourceRecord record = new(wire);

        DnsMXRecordData mx = Assert.IsType<DnsMXRecordData>(record.RDATA);
        Assert.Equal(10, mx.Preference);
        Assert.Equal("mail.example", mx.Exchange);
        Assert.Equal(wire.Length, wire.Position);
    }

    [Theory]
    [InlineData(DnsResourceRecordType.A)]
    [InlineData(DnsResourceRecordType.AAAA)]
    [InlineData(DnsResourceRecordType.MX)]
    [InlineData(DnsResourceRecordType.SRV)]
    public void AnEmptyRdata_IsReadAsEmptyAndLeavesTheNextRecord(DnsResourceRecordType type)
    {
        byte[] next = Record(DnsResourceRecordType.A, Address.Length, Address);
        using MemoryStream wire = new([.. Record(type, 0, []), .. next]);

        DnsResourceRecord empty = new(wire);
        DnsResourceRecord following = new(wire);

        Assert.Equal(0, empty.RDATA.RDLENGTH);
        Assert.Equal("192.0.2.1", following.RDATA.ToString());
    }

    /// <summary>A record named example, class IN, TTL 60, claiming <paramref name="rdLength"/>.</summary>
    private static byte[] Record(DnsResourceRecordType type, int rdLength, byte[] rdata)
    {
        byte[] name = [7, (byte)'e', (byte)'x', (byte)'a', (byte)'m', (byte)'p', (byte)'l', (byte)'e', 0];
        byte[] record = new byte[name.Length + 10 + rdata.Length];
        Span<byte> span = record;

        name.CopyTo(span);
        span = span[name.Length..];
        Write16(span, (ushort)type);
        Write16(span[2..], (ushort)DnsClass.IN);
        span[4..8].Clear();
        span[7] = 60;
        Write16(span[8..], (ushort)rdLength);
        rdata.CopyTo(span[10..]);
        return record;
    }

    private static void Write16(Span<byte> span, ushort value)
    {
        span[0] = (byte)(value >> 8);
        span[1] = (byte)value;
    }
}
