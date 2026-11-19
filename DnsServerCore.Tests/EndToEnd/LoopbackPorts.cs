using System;
using System.Net;
using System.Net.Sockets;

namespace DnsServerCore.Tests.EndToEnd;

/// <remarks>
/// This file has no test framework dependency, because the load tools under tools/perf compile it too.
/// </remarks>
internal static class LoopbackPorts
{
    /// <summary>A loopback port free on both UDP and TCP.</summary>
    public static int Free()
    {
        while (true)
        {
            using Socket udp = new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            udp.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            int port = ((IPEndPoint)(udp.LocalEndPoint ?? throw new InvalidOperationException("Not bound."))).Port;

            using Socket tcp = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            try
            {
                tcp.Bind(new IPEndPoint(IPAddress.Loopback, port));
                return port;
            }
            catch (SocketException)
            {
            }
        }
    }
}
