#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace DnsServerCore.Dhcp;

/// <summary>
/// What turning a scope on or off touches outside the process: the host's interfaces, read to find the scope's, and
/// the DHCP port bound on them. The server binds real sockets; tests replace it so a scope turns on without root.
/// </summary>
internal interface IDhcpNetwork
{
    /// <summary>The IPv4 addresses of the interfaces that are up, in the order the system lists them.</summary>
    IReadOnlyList<InterfaceAddress> ReadInterfaces();

    void Bind(IPEndPoint endPoint);

    void Unbind(IPEndPoint endPoint);
}

/// <summary>How an interface got its addresses, as far as the platform can tell.</summary>
internal enum AddressAssignment : byte
{
    /// <summary>The platform doesn't report DHCP, or the interface has only IPv6 DHCP servers.</summary>
    Unknown,
    Static,
    Dhcp,
}

/// <param name="Index">The interface's IPv4 index, which a received packet names.</param>
/// <param name="DhcpServer">The IPv4 DHCP server that configured the interface, or null.</param>
internal readonly record struct InterfaceAddress(
    IPAddress Address,
    int Index,
    AddressAssignment Assignment,
    IPAddress? DhcpServer
);

internal static class SystemInterfaces
{
    public static IReadOnlyList<InterfaceAddress> Read()
    {
        List<InterfaceAddress> addresses = [];

        foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up)
                continue;

            IPInterfaceProperties properties = nic.GetIPProperties();
            List<IPAddress> ipv4 = [.. properties.UnicastAddresses
                .Select(static unicast => unicast.Address)
                .Where(static address => address.AddressFamily == AddressFamily.InterNetwork)];

            if (ipv4.Count == 0)
                continue;

            AddressAssignment assignment = AddressAssignment.Unknown;
            IPAddress? dhcpServer = null;
            // Other platforms throw when asked for DHCP server addresses.
            if (OperatingSystem.IsWindows() || OperatingSystem.IsLinux())
            {
                dhcpServer = properties.DhcpServerAddresses
                    .FirstOrDefault(static server => server.AddressFamily == AddressFamily.InterNetwork);

                if (dhcpServer is not null)
                    assignment = AddressAssignment.Dhcp;
                else if (properties.DhcpServerAddresses.Count == 0)
                    assignment = AddressAssignment.Static;
            }

            int index = properties.GetIPv4Properties().Index;
            foreach (IPAddress address in ipv4)
                addresses.Add(new InterfaceAddress(address, index, assignment, dhcpServer));
        }

        return addresses;
    }
}
