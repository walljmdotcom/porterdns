#nullable enable

using System.Collections.Generic;
using DnsServerCore.Dhcp;

namespace DnsServerCore.Devices;

internal static class DhcpLeases
{
    /// <summary>
    /// Every scope's leases with an Ethernet MAC, as the device registry reads them. Offers still being made are left
    /// out, and so is everything when the server runs no DHCP server.
    /// </summary>
    public static IReadOnlyList<DeviceLease> Read(DhcpServer? dhcp)
    {
        List<DeviceLease> leases = [];
        if (dhcp is null)
            return leases;

        foreach (Scope scope in dhcp.Scopes.Values)
        {
            foreach (Lease lease in scope.Leases.Values)
            {
                if ((lease.Type == LeaseType.None) || (lease.Address is null)
                    || (lease.HardwareAddress is not { Length: 6 } hardwareAddress))
                {
                    continue;
                }

                leases.Add(
                    new DeviceLease(
                        scope.Name,
                        lease.Address,
                        MacAddress.FromBytes(hardwareAddress),
                        lease.HostName,
                        lease.Type == LeaseType.Reserved,
                        lease.LeaseObtained,
                        lease.LeaseExpires
                    )
                );
            }
        }

        return leases;
    }
}
