using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using DnsServerCore.Dhcp;

namespace DnsServerCore.Tests.Dhcp;

/// <summary>
/// Interfaces the tests list, and a DHCP port that binds without a socket. Each bind is counted, so a test can see
/// that turning a scope off released what turning it on took.
/// </summary>
internal sealed class FakeDhcpNetwork : IDhcpNetwork
{
    private readonly Lock _lock = new();
    private readonly List<IPEndPoint> _bound = [];
    private IReadOnlyList<InterfaceAddress> _interfaces = [];

    /// <summary>When set, every bind fails as a port another process holds does.</summary>
    public bool RefuseBinds { get; set; }

    /// <summary>The end points bound now, as text in ordinal order, one entry per bind.</summary>
    public IReadOnlyList<string> Bound
    {
        get
        {
            lock (_lock)
                return [.. _bound.Select(static endPoint => endPoint.ToString()).Order(StringComparer.Ordinal)];
        }
    }

    public static InterfaceAddress Static(IPAddress address, int index) =>
        new(address, index, AddressAssignment.Static, null);

    public static InterfaceAddress Static(string address, int index) => Static(IPAddress.Parse(address), index);

    public void SetInterfaces(params InterfaceAddress[] interfaces)
    {
        lock (_lock)
            _interfaces = interfaces;
    }

    public IReadOnlyList<InterfaceAddress> ReadInterfaces()
    {
        lock (_lock)
            return _interfaces;
    }

    public void Bind(IPEndPoint endPoint)
    {
        if (RefuseBinds)
            throw new SocketException((int)SocketError.AddressAlreadyInUse);

        lock (_lock)
            _bound.Add(endPoint);
    }

    public void Unbind(IPEndPoint endPoint)
    {
        lock (_lock)
            _bound.Remove(endPoint);
    }
}
