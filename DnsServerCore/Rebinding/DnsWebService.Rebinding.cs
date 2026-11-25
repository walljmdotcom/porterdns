#nullable enable

using System;
using System.Threading;
using System.Threading.Tasks;
using DnsServerCore.Api;
using DnsServerCore.Auth;
using DnsServerCore.Data;
using DnsServerCore.Dns;
using DnsServerCore.Forwarding;
using DnsServerCore.Rebinding;

namespace DnsServerCore;

public sealed partial class DnsWebService
{
    private RebindingProtection? _rebinding;

    RebindingProtection IApiHost.Rebinding =>
        _rebinding ?? throw new InvalidOperationException("Rebinding protection starts with the service.");

    /// <summary>
    /// Loads rebinding protection, taking its settings from upstream's app the first time, and has the DNS server
    /// filter answers through it. Call it before the imported files are moved aside and before DNS answers.
    /// </summary>
    private async Task StartRebindingAsync(DataStore data)
    {
        _rebinding = await RebindingProtection.OpenAsync(
            data.Porter,
            _configFolder,
            _dnsServer.TookDefaultSettings,
            _log,
            CancellationToken.None
        );
        _dnsServer.Rebinding = _rebinding;
    }

    private ForwardingRules? _forwardingRules;

    ForwardingRules IApiHost.ForwardingRules =>
        _forwardingRules ?? throw new InvalidOperationException("Forwarding rules start with the service.");

    /// <summary>
    /// Loads the forwarding rules, taking them from upstream's app the first time, and has the DNS server ask them.
    /// Call it before the imported files are moved aside and before DNS answers.
    /// </summary>
    private async Task StartForwardingRulesAsync(DataStore data)
    {
        _forwardingRules = await ForwardingRules.OpenAsync(
            data.Porter,
            _configFolder,
            _log,
            name => _dnsServer.SpecialZoneManager.IsLocallyServedZone(name),
            TimeProvider.System,
            CancellationToken.None
        );
        _dnsServer.ForwardingRules = _forwardingRules;
    }

    private ForwarderHealth? _forwarderHealth;

    /// <summary>What a forwarder's health check asks it with. Tests set one that reaches no network.</summary>
    internal ForwarderProbe? ForwarderProbe { get; set; }

    ForwarderHealth IApiHost.ForwarderHealth =>
        _forwarderHealth ?? throw new InvalidOperationException("Forwarder health starts with the service.");

    /// <summary>Starts checking the listed forwarders, and tells the web UI when one goes down or comes back.
    /// </summary>
    private void StartForwarderHealth()
    {
        _forwarderHealth = new ForwarderHealth(
            () => _dnsServer.ConfiguredForwarders,
            ForwarderProbe ?? _dnsServer.ProbeForwarderAsync,
            TimeProvider.System
        );
        _forwarderHealth.Changed += view =>
        {
            bool up = view.Status == ForwarderStatus.Up;
            string forwarder = view.Forwarder.OriginalAddress;
            string message = up
                ? "The forwarder " + forwarder + " is answering again."
                : "The forwarder " + forwarder + " stopped answering: " + view.LastError;
            _log.Write(message);
            _apiEvents.PublishNotice(
                PermissionSection.Settings,
                new NoticeEvent(up ? NoticeLevel.Info : NoticeLevel.Warning, message, "/settings/forwarders")
            );
        };
        _forwarderHealth.Start();
    }

    private async Task StopForwarderHealthAsync()
    {
        if (_forwarderHealth is not null)
            await _forwarderHealth.DisposeAsync();

        _forwarderHealth = null;
    }
}
