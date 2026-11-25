#nullable enable

using System;
using System.Globalization;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using DnsServerCore.Api;
using DnsServerCore.Auth;
using DnsServerCore.Blocking;
using DnsServerCore.Data;
using TechnitiumLibrary.Net.Http.Client;

namespace DnsServerCore;

/// <summary>The core blocking in the web service: opened on porter.db before DNS starts, closed at stop.</summary>
public sealed partial class DnsWebService
{
    private BlockingManager? _blocking;

    /// <summary>
    /// Makes the handler block list downloads use. Null, the default, uses the server's proxy and resolver. Tests
    /// replace it before the service starts, so no test reaches a real list.
    /// </summary>
    internal BlockListHttpHandlerFactory? BlockListHttpHandler { get; set; }

    BlockingManager IApiHost.Blocking =>
        _blocking ?? throw new InvalidOperationException("Blocking starts with the service.");

    private async Task StartBlockingAsync(DataStore data)
    {
        _blocking = await BlockingManager.OpenAsync(
            data.Porter,
            _configFolder,
            _dnsServer.FirstStartBlockListUrls,
            _log,
            BlockListHttpHandler ?? CreateBlockListHttpHandler,
            // The device registry opens after DNS starts. Until then every client is unknown, and so in Everyone.
            address => _deviceRegistry?.IdOfAddress(address),
            TimeProvider.System,
            CancellationToken.None
        );

        _blocking.ListRefreshed += PublishListNotice;
        _blocking.PauseChanged += PublishPause;
        _dnsServer.Blocking = _blocking;
        _blocking.Start();
    }

    private void PublishListNotice(BlockingListView list, string? error) =>
        _apiEvents.PublishNotice(
            PermissionSection.Blocking,
            error is null
                ? new NoticeEvent(
                    NoticeLevel.Info,
                    list.Name + " was updated: " + list.EntryCount.ToString("N0", CultureInfo.InvariantCulture)
                        + " entries.",
                    "/blocking"
                )
                : new NoticeEvent(
                    NoticeLevel.Error,
                    list.Name + " couldn't be updated. " + error,
                    "/blocking"
                )
        );

    private void PublishPause(BlockingPauseView pause) => _apiEvents.PublishPause(BlockingEndpoints.Describe(pause));

    private async Task StopBlockingAsync()
    {
        if (_dnsServer is not null)
            _dnsServer.Blocking = null;

        if (_blocking is not null)
        {
            _blocking.ListRefreshed -= PublishListNotice;
            _blocking.PauseChanged -= PublishPause;
            await _blocking.DisposeAsync();
            _blocking = null;
        }
    }

    private HttpMessageHandler CreateBlockListHttpHandler() =>
        new HttpClientNetworkHandler
        {
            Proxy = _dnsServer.Proxy,
            NetworkType = HttpClientNetworkHandler.GetNetworkType(_dnsServer.IPv6Mode),
            DnsClient = _dnsServer,
        };
}
