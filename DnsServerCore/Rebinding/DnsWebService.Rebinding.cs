#nullable enable

using System;
using System.Threading;
using System.Threading.Tasks;
using DnsServerCore.Api;
using DnsServerCore.Data;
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
        _rebinding = await RebindingProtection.OpenAsync(data.Porter, _configFolder, _log, CancellationToken.None);
        _dnsServer.Rebinding = _rebinding;
    }
}
