#nullable enable

using System;
using System.Net.Sockets;

namespace DnsServerCore;

/// <summary>The UDP sockets the DNS and DHCP servers listen on.</summary>
internal static class UdpListenerSockets
{
    /// <summary>
    /// An unbound UDP socket whose every received datagram reports the address it was sent to, through
    /// <see cref="SocketReceiveMessageFromResult.PacketInformation"/>.
    /// </summary>
    /// <remarks>
    /// .NET asks the kernel for that address only at the first <c>ReceiveMessageFrom</c>, and a datagram queued
    /// before then reports none. The option is set here, before the socket is bound, so none can arrive without it.
    /// </remarks>
    public static Socket Create(AddressFamily addressFamily)
    {
        Socket socket = new(addressFamily, SocketType.Dgram, ProtocolType.Udp);

        try
        {
            if (OperatingSystem.IsWindows())
            {
                // Without this, an ICMP port unreachable reply to an answer fails the next ReceiveFrom.
                const uint IOC_IN = 0x80000000;
                const uint IOC_VENDOR = 0x18000000;
                const uint SIO_UDP_CONNRESET = IOC_IN | IOC_VENDOR | 12;

                socket.IOControl((IOControlCode)SIO_UDP_CONNRESET, [Convert.ToByte(false)], null);
            }

            // Lets one port be bound on several addresses.
            if (Environment.OSVersion.Platform == PlatformID.Unix)
                socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, 1);

            SocketOptionLevel level = addressFamily == AddressFamily.InterNetworkV6
                ? SocketOptionLevel.IPv6
                : SocketOptionLevel.IP;
            socket.SetSocketOption(level, SocketOptionName.PacketInformation, true);

            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }
}
