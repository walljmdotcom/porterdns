#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using DnsServerCore.Api;
using DnsServerCore.Auth;
using DnsServerCore.Data;
using DnsServerCore.Devices;
using TechnitiumLibrary.Net.Dns;
using TechnitiumLibrary.Net.Dns.ResourceRecords;
using TechnitiumLibrary.Net.Http.Client;

namespace DnsServerCore;

public sealed partial class DnsWebService
{
    private const int ReverseLookupTimeoutMs = 2000;

    private VendorRegistry? _vendorRegistry;
    private DeviceRegistry? _deviceRegistry;

    /// <summary>Where the device registry reads the ARP table. Tests replace it before the service starts.</summary>
    internal IArpSource ArpSource { get; set; } = new ProcNetArpSource();

    /// <summary>
    /// Makes the handler vendor registry downloads use. Null, the default, uses the server's proxy and resolver with
    /// redirects off. Tests replace it before the service starts, so no test reaches IEEE.
    /// </summary>
    internal VendorHttpHandlerFactory? VendorRegistryHttpHandler { get; set; }

    DeviceRegistry IApiHost.Devices =>
        _deviceRegistry ?? throw new InvalidOperationException("The device registry starts with the service.");

    VendorRegistry IApiHost.VendorRegistry =>
        _vendorRegistry ?? throw new InvalidOperationException("The vendor registry starts with the service.");

    private async Task StartDeviceRegistriesAsync(DataStore data)
    {
        _vendorRegistry = await VendorRegistry.OpenAsync(
            data.Porter,
            Path.Combine(_appFolder, "vendors"),
            _log,
            VendorRegistryHttpHandler ?? CreateVendorHttpHandler,
            TimeProvider.System,
            CancellationToken.None
        );
        _vendorRegistry.Refreshed += PublishVendorNotice;
        _vendorRegistry.Start();

        _deviceRegistry = await DeviceRegistry.OpenAsync(
            data.Porter,
            _log,
            ArpSource,
            ReadLeases,
            ResolveReverseNameAsync,
            TimeProvider.System,
            CancellationToken.None
        );
        _dnsServer.ClientQueried = _deviceRegistry.ObserveQuery;
        _deviceRegistry.Start();
    }

    private async Task StopDeviceRegistriesAsync()
    {
        if (_dnsServer is not null)
            _dnsServer.ClientQueried = null;

        if (_deviceRegistry is not null)
        {
            await _deviceRegistry.DisposeAsync();
            _deviceRegistry = null;
        }

        if (_vendorRegistry is not null)
        {
            _vendorRegistry.Refreshed -= PublishVendorNotice;
            await _vendorRegistry.DisposeAsync();
            _vendorRegistry = null;
        }
    }

    private void PublishVendorNotice(bool succeeded, string message) =>
        _apiEvents.PublishNotice(
            PermissionSection.Devices,
            new NoticeEvent(succeeded ? NoticeLevel.Info : NoticeLevel.Error, message, null)
        );

    private HttpClientNetworkHandler CreateVendorHttpHandler()
    {
        HttpClientNetworkHandler handler = new()
        {
            Proxy = _dnsServer.Proxy,
            NetworkType = HttpClientNetworkHandler.GetNetworkType(_dnsServer.IPv6Mode),
            DnsClient = _dnsServer,
        };

        handler.InnerHandler.AllowAutoRedirect = false;
        handler.InnerHandler.AutomaticDecompression = DecompressionMethods.None;
        return handler;
    }

    private IReadOnlyList<DeviceLease> ReadLeases() => DhcpLeases.Read(_dhcpServer);

    /// <summary>Asks this server for the address's PTR record, in process.</summary>
    private async Task<string?> ResolveReverseNameAsync(IPAddress address, CancellationToken cancellationToken)
    {
        DnsDatagram? response = await _dnsServer.DirectQueryAsync(
            new DnsQuestionRecord(address, DnsClass.IN),
            ReverseLookupTimeoutMs,
            cancellationToken: cancellationToken
        );

        if (response is null)
            return null;

        foreach (DnsResourceRecord answer in response.Answer)
        {
            if (answer.RDATA is DnsPTRRecordData ptr)
                return ptr.Domain;
        }

        return null;
    }
}
