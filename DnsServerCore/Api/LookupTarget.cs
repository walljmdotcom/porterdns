#nullable enable

using System;
using System.Collections.Generic;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using DnsServerCore.Dns;
using TechnitiumLibrary.Net.Dns;

namespace DnsServerCore.Api;

/// <summary>
/// A server other than this one that a lookup asks, with the one address Porter will connect to. Porter sends the
/// query on the caller's behalf, so the address is checked before anything is sent: it must be one a DNS server can
/// sit at, and on this host it must not be a port the web service listens on.
/// </summary>
/// <param name="Server">The parsed server, its address resolved, for the protocol asked for.</param>
/// <param name="EndPoint">The address and port every connection goes to.</param>
internal sealed record LookupTarget(NameServerAddress Server, IPEndPoint EndPoint)
{
    private const int MaxServerChars = 512;
    private const string Field = "server";

    /// <summary>
    /// Parses <paramref name="text"/> in the engine's name server format, switches it to
    /// <paramref name="protocol"/>, resolves a host name through this server, and checks the address.
    /// </summary>
    /// <exception cref="ApiProblemException">A 422 naming what's wrong with the server.</exception>
    public static async Task<LookupTarget> ResolveAsync(
        string text,
        DnsTransportProtocol protocol,
        IApiHost host,
        CancellationToken cancellationToken
    )
    {
        NameServerAddress server = Parse(text, protocol);

        if ((protocol == DnsTransportProtocol.Https)
            && !string.Equals(server.DoHEndPoint?.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            throw Invalid("Give an https:// URL for DNS over HTTPS.");
        }

        if (server.IPEndPoint is null)
        {
            DnsServer dns = host.DnsServer;
            try
            {
                await server.ResolveIPAddressAsync(dns, dns.IPv6Mode, cancellationToken);
            }
            catch (Exception ex) when (ex is DnsClientException or TimeoutException or SocketException)
            {
                throw Invalid("Porter couldn't find an address for " + server.Host + ".");
            }
        }

        if (server.IPEndPoint is not IPEndPoint endPoint)
            throw Invalid("Porter couldn't find an address for " + server.Host + ".");

        IPAddress address = endPoint.Address.IsIPv4MappedToIPv6 ? endPoint.Address.MapToIPv4() : endPoint.Address;
        if (UnroutableKind(address) is string kind)
            throw Invalid(address + " is " + kind + ", which a lookup can't ask.");

        if (IsThisHost(address) && host.IsWebServicePort(endPoint.Port))
            throw Invalid("Port " + endPoint.Port + " on this host is Porter's web console, not a DNS server.");

        return new LookupTarget(server, new IPEndPoint(address, endPoint.Port));
    }

    private static NameServerAddress Parse(string text, DnsTransportProtocol protocol)
    {
        string trimmed = text.Trim();
        if (trimmed.Length == 0)
            throw Invalid("Enter a server.");

        if (trimmed.Length > MaxServerChars)
            throw Invalid("A server is at most " + MaxServerChars + " characters.");

        try
        {
            NameServerAddress server = NameServerAddress.Parse(trimmed);
            return server.Protocol == protocol ? server : server.Clone(protocol);
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or OverflowException
            or NotSupportedException or IndexOutOfRangeException)
        {
            throw Invalid("Give an IP address or host name with an optional port, or an https:// URL.");
        }
    }

    /// <summary>
    /// Why no DNS server can be at <paramref name="address"/>, or null when one can. Link-local addresses are
    /// refused too, since they hold cloud metadata services rather than resolvers.
    /// </summary>
    internal static string? UnroutableKind(IPAddress address)
    {
        if (address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any))
            return "the unspecified address";

        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (address.IsIPv6Multicast)
                return "a multicast address";

            return address.IsIPv6LinkLocal ? "a link-local address" : null;
        }

        Span<byte> bytes = stackalloc byte[4];
        if (!address.TryWriteBytes(bytes, out _))
            return "not an address";

        return bytes[0] switch
        {
            0 => "in 0.0.0.0/8, which means this network",
            >= 224 and <= 239 => "a multicast address",
            255 when (bytes[1] == 255) && (bytes[2] == 255) && (bytes[3] == 255) => "the broadcast address",
            >= 240 => "a reserved address",
            169 when bytes[1] == 254 => "a link-local address",
            _ => null,
        };
    }

    /// <summary>Whether the address is loopback or one of this host's own interface addresses.</summary>
    internal static bool IsThisHost(IPAddress address)
    {
        if (IPAddress.IsLoopback(address))
            return true;

        foreach (NetworkInterface networkInterface in NetworkInterface.GetAllNetworkInterfaces())
        {
            foreach (UnicastIPAddressInformation unicast in networkInterface.GetIPProperties().UnicastAddresses)
            {
                if (SameAddress(unicast.Address, address))
                    return true;
            }
        }

        return false;
    }

    /// <summary>Equal addresses, ignoring an IPv6 scope ID, which a typed address usually lacks.</summary>
    private static bool SameAddress(IPAddress x, IPAddress y)
    {
        if (x.AddressFamily != y.AddressFamily)
            return false;

        Span<byte> xBytes = stackalloc byte[16];
        Span<byte> yBytes = stackalloc byte[16];
        return x.TryWriteBytes(xBytes, out int xLength) && y.TryWriteBytes(yBytes, out int yLength)
            && xBytes[..xLength].SequenceEqual(yBytes[..yLength]);
    }

    private static ApiProblemException Invalid(string message) =>
        new(ApiProblem.ValidationFailed(new Dictionary<string, string[]> { [Field] = [message] }));
}
