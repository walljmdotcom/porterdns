#nullable enable

using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Threading;
using TechnitiumLibrary.Net.Dns;

namespace DnsServerCore.Dns;

/// <summary>
/// How many queries each client address sent in each of the last 60 minutes, over UDP and over every other
/// protocol, which the rate limit samples. It counts the queries the server answered and the ones the rate limit
/// dropped, and leaves out the other dropped ones.
/// </summary>
internal sealed class ClientQueryRates
{
    private const int Slots = 60;

    private readonly Lock _gate = new();
    private readonly Minute[] _minutes = new Minute[Slots];

    public ClientQueryRates()
    {
        for (int i = 0; i < Slots; i++)
            _minutes[i] = new Minute();
    }

    /// <summary>Counts one query from <paramref name="client"/> in the minute <paramref name="at"/> falls in.</summary>
    public void Add(DateTime at, IPAddress client, DnsTransportProtocol protocol)
    {
        if (client.IsIPv4MappedToIPv6)
            client = client.MapToIPv4();

        long minute = at.Ticks / TimeSpan.TicksPerMinute;
        lock (_gate)
        {
            Minute slot = _minutes[minute % Slots];
            if (slot.Number != minute)
            {
                slot.Counts.Clear();
                slot.Number = minute;
            }

            ref (long Udp, long Other) counts =
                ref CollectionsMarshal.GetValueRefOrAddDefault(slot.Counts, client, out _);
            if (protocol == DnsTransportProtocol.Udp)
                counts.Udp++;
            else
                counts.Other++;
        }
    }

    /// <summary>
    /// The UDP and other queries of every client network over the last <paramref name="minutes"/> minutes, the one
    /// still going included, with each address counted in its network of each prefix length.
    /// </summary>
    public Dictionary<ClientSubnet, (long, long)> Latest(
        int minutes,
        IEnumerable<int> ipv4Prefixes,
        IEnumerable<int> ipv6Prefixes
    )
    {
        long now = DateTime.UtcNow.Ticks / TimeSpan.TicksPerMinute;
        Dictionary<ClientSubnet, (long, long)> subnets = [];

        lock (_gate)
        {
            for (long minute = now - Math.Min(minutes, Slots) + 1; minute <= now; minute++)
            {
                Minute slot = _minutes[minute % Slots];
                if (slot.Number != minute)
                    continue;

                foreach ((IPAddress client, (long udp, long other)) in slot.Counts)
                {
                    IEnumerable<int> prefixes = client.AddressFamily switch
                    {
                        AddressFamily.InterNetwork => ipv4Prefixes,
                        AddressFamily.InterNetworkV6 => ipv6Prefixes,
                        _ => throw new NotSupportedException("AddressFamily not supported."),
                    };

                    foreach (int prefix in prefixes)
                    {
                        ref (long Udp, long Other) sum = ref CollectionsMarshal.GetValueRefOrAddDefault(
                            subnets,
                            ClientSubnet.Create(client, (byte)prefix),
                            out _
                        );
                        sum.Udp += udp;
                        sum.Other += other;
                    }
                }
            }
        }

        return subnets;
    }

    /// <summary>One minute's counts, numbered in minutes since 0001-01-01.</summary>
    private sealed class Minute
    {
        public long Number = -1;
        public readonly Dictionary<IPAddress, (long Udp, long Other)> Counts = [];
    }
}
