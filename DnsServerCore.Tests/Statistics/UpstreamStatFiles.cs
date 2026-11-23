using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using TechnitiumLibrary.Net.Dns;
using TechnitiumLibrary.Net.Dns.ResourceRecords;

namespace DnsServerCore.Tests.Statistics;

/// <summary>What one upstream stat counter holds: a minute's counts, or a day's.</summary>
internal sealed record StatCount
{
    public long Queries { get; init; }
    public long NoError { get; init; }
    public long ServerFailure { get; init; }
    public long NxDomain { get; init; }
    public long Refused { get; init; }
    public long Authoritative { get; init; }
    public long Recursive { get; init; }
    public long Cached { get; init; }
    public long Blocked { get; init; }
    public long Dropped { get; init; }

    /// <summary>The count of clients, which in a day's counter can pass the clients listed.</summary>
    public long Clients { get; init; }

    public (string Name, long Hits)[] Domains { get; init; } = [];
    public (string Name, long Hits)[] BlockedDomains { get; init; } = [];
    public (DnsResourceRecordType Type, long Hits)[] QueryTypes { get; init; } = [];
    public (DnsTransportProtocol Protocol, long Hits)[] Protocols { get; init; } = [];
    public (string Address, long Udp, long Tcp)[] ClientHits { get; init; } = [];
}

/// <summary>
/// Writes statistics files in the format upstream 15.6.2 keeps under stats/, byte by byte and without the server's
/// own writer, so a test of the server's reader doesn't lean on its writer.
/// </summary>
internal static class UpstreamStatFiles
{
    /// <summary>Writes stats/yyyyMMddHH.stat: the hour's 60 minute counters, empty where none is given.</summary>
    public static void WriteHour(ConfigFolder folder, DateTime hour, Dictionary<int, StatCount> minutes)
    {
        using BinaryWriter writer = Create(folder, hour.ToString("yyyyMMddHH", CultureInfo.InvariantCulture) + ".stat");
        writer.Write("HS"u8);
        writer.Write((byte)1);

        for (int minute = 0; minute < 60; minute++)
            Write(writer, minutes.GetValueOrDefault(minute) ?? new StatCount());
    }

    /// <summary>Writes stats/yyyyMMdd.dstat: the day's one counter.</summary>
    public static void WriteDay(ConfigFolder folder, DateTime day, StatCount count)
    {
        using BinaryWriter writer = Create(folder, day.ToString("yyyyMMdd", CultureInfo.InvariantCulture) + ".dstat");
        Write(writer, count);
    }

    private static BinaryWriter Create(ConfigFolder folder, string name)
    {
        Directory.CreateDirectory(folder.PathOf("stats"));
        return new BinaryWriter(File.Create(Path.Combine(folder.PathOf("stats"), name)));
    }

    private static void Write(BinaryWriter writer, StatCount count)
    {
        writer.Write("SC"u8);
        writer.Write((byte)10);

        writer.Write(count.Queries);
        writer.Write(count.NoError);
        writer.Write(count.ServerFailure);
        writer.Write(count.NxDomain);
        writer.Write(count.Refused);
        writer.Write(count.Authoritative);
        writer.Write(count.Recursive);
        writer.Write(count.Cached);
        writer.Write(count.Blocked);
        writer.Write(count.Dropped);
        writer.Write(count.Clients);

        foreach ((string Name, long Hits)[] domains in new[] { count.Domains, count.BlockedDomains })
        {
            writer.Write(domains.Length);
            foreach ((string name, long hits) in domains)
            {
                byte[] bytes = Encoding.UTF8.GetBytes(name);
                writer.Write((byte)bytes.Length);
                writer.Write(bytes);
                writer.Write(hits);
            }
        }

        writer.Write(count.QueryTypes.Length);
        foreach ((DnsResourceRecordType type, long hits) in count.QueryTypes)
        {
            writer.Write((ushort)type);
            writer.Write(hits);
        }

        writer.Write(count.Protocols.Length);
        foreach ((DnsTransportProtocol protocol, long hits) in count.Protocols)
        {
            writer.Write((byte)protocol);
            writer.Write(hits);
        }

        writer.Write(count.ClientHits.Length);
        foreach ((string address, long udp, long tcp) in count.ClientHits)
        {
            IPAddress ip = IPAddress.Parse(address);
            writer.Write((byte)(ip.AddressFamily == AddressFamily.InterNetwork ? 1 : 2));
            writer.Write(ip.GetAddressBytes());
            writer.Write(udp);
            writer.Write(tcp);
        }
    }
}
