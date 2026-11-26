using System;
using System.Net;
using System.Net.Sockets;
using System.Threading.Tasks;
using Xunit;

namespace DnsServerCore.Tests;

/// <summary>
/// The DNS and DHCP servers bind a listener before its reader first asks for a datagram, and a busy thread pool can
/// hold that reader back while queries queue. A queued datagram that reported no destination address was dropped.
/// </summary>
public sealed class UdpListenerSocketsTests
{
    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("::1")]
    public async Task DatagramsQueuedBeforeTheFirstReceive_ReportTheAddressTheyWereSentTo(string address)
    {
        IPAddress local = IPAddress.Parse(address);
        Assert.SkipWhen(
            local.AddressFamily == AddressFamily.InterNetworkV6 && !Socket.OSSupportsIPv6,
            "This machine has no IPv6."
        );

        using Socket listener = UdpListenerSockets.Create(local.AddressFamily);
        listener.Bind(new IPEndPoint(local, 0));
        EndPoint listening = listener.LocalEndPoint ?? throw new InvalidOperationException("Not bound.");

        using Socket client = new(local.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
        client.SendTo([1], listening);
        client.SendTo([2], listening);
        Assert.True(listener.Poll(TimeSpan.FromSeconds(5), SelectMode.SelectRead), "Nothing arrived.");

        byte[] buffer = new byte[16];
        EndPoint any = new IPEndPoint(
            local.AddressFamily == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any,
            0
        );
        for (int i = 0; i < 2; i++)
        {
            SocketReceiveMessageFromResult received = await listener.ReceiveMessageFromAsync(
                buffer,
                SocketFlags.None,
                any,
                TestContext.Current.CancellationToken
            );

            Assert.Equal(local, received.PacketInformation.Address);
        }
    }
}
