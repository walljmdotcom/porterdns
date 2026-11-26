#nullable enable

using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using TechnitiumLibrary;
using TechnitiumLibrary.Net;

namespace DnsServerCore;

public sealed partial class DnsWebService
{
    private FormerWebService? _formerWebService;

    /// <summary>
    /// How long the web UI keeps answering at the addresses and ports it left after a settings change, so a browser
    /// there can follow it to the new ones.
    /// </summary>
    internal TimeSpan FormerAddressWindow { get; set; } = TimeSpan.FromMinutes(2);

    /// <summary>
    /// Restarts the web service on its current addresses and ports, then keeps it answering at the ones it left for
    /// <see cref="FormerAddressWindow"/>. If the new ones failed to bind and the service fell back to others, there
    /// is no window.
    /// </summary>
    private async Task RestartWebServiceAsync(
        IReadOnlyList<IPAddress> oldLocalAddresses,
        int oldHttpPort,
        int oldTlsPort
    )
    {
        IReadOnlyList<IPAddress> requestedAddresses =
            WebUtilities.GetValidKestrelLocalAddresses(_webServiceLocalAddresses);
        int requestedHttpPort = _webServiceHttpPort;
        int requestedTlsPort = _webServiceTlsPort;

        await StopWebServiceAsync();
        await TryStartWebServiceAsync(oldLocalAddresses, oldHttpPort, oldTlsPort);

        bool startedAsRequested = _webServiceLocalAddresses.HasSameItems(requestedAddresses)
            && (_webServiceHttpPort == requestedHttpPort) && (_webServiceTlsPort == requestedTlsPort);

        bool moved = !requestedAddresses.HasSameItems(WebUtilities.GetValidKestrelLocalAddresses(oldLocalAddresses))
            || (requestedHttpPort != oldHttpPort) || (requestedTlsPort != oldTlsPort);

        if (startedAsRequested && moved)
            await KeepFormerAddressesAsync(oldLocalAddresses, oldHttpPort, oldTlsPort);
    }

    /// <summary>
    /// Starts a second web service at the old addresses and ports, minus any the new listeners hold or overlap, such as
    /// an old address under a new wildcard on the same port, and closes it after the window.
    /// </summary>
    private async Task KeepFormerAddressesAsync(
        IReadOnlyList<IPAddress> oldLocalAddresses,
        int oldHttpPort,
        int oldTlsPort
    )
    {
        bool tls = _webServiceEnableTls && (_webServiceSslServerAuthenticationOptions is not null);
        List<WebServiceEndPoint> current = EndPointsOf(
            _webServiceLocalAddresses,
            _webServiceHttpPort,
            _webServiceTlsPort,
            tls
        );
        List<WebServiceEndPoint> former = EndPointsOf(
            WebUtilities.GetValidKestrelLocalAddresses(oldLocalAddresses),
            oldHttpPort,
            oldTlsPort,
            tls
        );

        former.RemoveAll(endPoint => current.Exists(endPoint.Overlaps));
        if (former.Count == 0)
            return;

        WebApplication app;
        try
        {
            app = await StartWebApplicationAsync(false, former);
        }
        catch (Exception ex)
        {
            _log.Write("Web Service could not keep answering at its former address.", ex);
            return;
        }

        FormerWebService formerWebService = new(app, new CancellationTokenSource(), former);

        if (Interlocked.Exchange(ref _formerWebService, formerWebService) is FormerWebService replaced)
            await CloseAsync(replaced);

        _ = CloseAfterWindowAsync(formerWebService);
    }

    private async Task CloseAfterWindowAsync(FormerWebService formerWebService)
    {
        try
        {
            await Task.Delay(FormerAddressWindow, formerWebService.Closing.Token);
        }
        catch (OperationCanceledException)
        {
            // A later restart or a stop closed it first.
            return;
        }

        FormerWebService? current = Interlocked.CompareExchange(ref _formerWebService, null, formerWebService);
        if (ReferenceEquals(current, formerWebService))
        {
            await CloseAsync(formerWebService);
            _log.Write("Web Service stopped answering at its former address.");
        }
    }

    private async Task CloseFormerWebServiceAsync()
    {
        if (Interlocked.Exchange(ref _formerWebService, null) is FormerWebService formerWebService)
            await CloseAsync(formerWebService);
    }

    private async Task CloseAsync(FormerWebService formerWebService)
    {
        await formerWebService.Closing.CancelAsync();

        try
        {
            await formerWebService.App.DisposeAsync();
        }
        catch (Exception ex)
        {
            _log.Write(ex);
        }
    }

    private static List<WebServiceEndPoint> EndPointsOf(
        IReadOnlyList<IPAddress> addresses,
        int httpPort,
        int tlsPort,
        bool tls
    )
    {
        List<WebServiceEndPoint> endPoints = new(addresses.Count * 2);

        foreach (IPAddress address in addresses)
        {
            endPoints.Add(new WebServiceEndPoint(address, httpPort, false));

            if (tls)
                endPoints.Add(new WebServiceEndPoint(address, tlsPort, true));
        }

        return endPoints;
    }

    /// <summary>
    /// Whether the web service listens on <paramref name="port"/>: its HTTP and HTTPS ports, and while the window
    /// lasts, the ports it left. The HTTPS port counts even with TLS off, so turning TLS on changes nothing here.
    /// </summary>
    internal bool IsWebServicePort(int port)
    {
        if ((port == _webServiceHttpPort) || (port == _webServiceTlsPort))
            return true;

        if (Volatile.Read(ref _formerWebService) is not FormerWebService former)
            return false;

        foreach (WebServiceEndPoint endPoint in former.EndPoints)
        {
            if (endPoint.Port == port)
                return true;
        }

        return false;
    }

    private sealed record FormerWebService(
        WebApplication App,
        CancellationTokenSource Closing,
        IReadOnlyList<WebServiceEndPoint> EndPoints
    );

    private readonly record struct WebServiceEndPoint(IPAddress Address, int Port, bool Tls)
    {
        /// <summary>
        /// Whether the two can't both be bound: the same port, and the same address or a wildcard covering the other.
        /// [::] listens dual-mode, so it covers IPv4 too.
        /// </summary>
        public bool Overlaps(WebServiceEndPoint other)
        {
            if (Port != other.Port)
                return false;

            if (Address.Equals(other.Address) || Address.Equals(IPAddress.IPv6Any)
                || other.Address.Equals(IPAddress.IPv6Any))
            {
                return true;
            }

            if (Address.Equals(IPAddress.Any))
                return other.Address.AddressFamily == AddressFamily.InterNetwork;

            return other.Address.Equals(IPAddress.Any) && (Address.AddressFamily == AddressFamily.InterNetwork);
        }
    }
}
