#nullable enable

using System;
using System.Net;
using System.Net.Sockets;

namespace DnsServerCore.Api;

/// <summary>Whether a settings change can move a listener: the new end point is free to bind.</summary>
internal static class ListenEndPoints
{
    /// <summary>
    /// Whether a listener on <paramref name="held"/> keeps <paramref name="wanted"/> from being bound until it closes:
    /// the same port, and the same address or a wildcard on either side.
    /// </summary>
    public static bool Overlaps(IPEndPoint held, IPEndPoint wanted)
    {
        if (held.Port != wanted.Port)
            return false;

        if (held.Address.Equals(wanted.Address))
            return true;

        return IsWildcard(held.Address) || IsWildcard(wanted.Address);
    }

    public static bool CanBind(IPEndPoint endPoint, SocketType socketType, ProtocolType protocolType)
    {
        try
        {
            using Socket socket = new(endPoint.AddressFamily, socketType, protocolType);

            // The servers' TCP listeners reuse addresses on Unix, so a closing connection doesn't block them either.
            if ((protocolType == ProtocolType.Tcp) && !OperatingSystem.IsWindows())
                socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);

            if (endPoint.AddressFamily == AddressFamily.InterNetworkV6)
                socket.DualMode = false;

            socket.Bind(endPoint);
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
    }

    private static bool IsWildcard(IPAddress address) =>
        address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any);
}
