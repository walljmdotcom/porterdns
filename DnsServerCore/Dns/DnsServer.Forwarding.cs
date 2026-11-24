#nullable enable

using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using TechnitiumLibrary.Net.Dns;
using TechnitiumLibrary.Net.Dns.ResourceRecords;

namespace DnsServerCore.Dns;

/// <summary>
/// The forwarders as the settings list them, apart from whether they are in use. The engine resolves through its
/// forwarders when it has any and from the root servers when it has none, so turning on "resolve from the root"
/// takes the list away from the engine and keeps it here for when the switch goes off again.
/// </summary>
public sealed partial class DnsServer
{
    /// <summary>
    /// The rules that send listed names to forwarders of their own, set by the web service once porter.db is open.
    /// Null in a server without them.
    /// </summary>
    internal Forwarding.ForwardingRules? ForwardingRules { get; set; }

    /// <summary>Whether the listed forwarders are set aside and names are resolved from the root servers.</summary>
    internal bool ResolveFromRoot => _resolveFromRoot;

    /// <summary>The forwarders the settings list, in use or set aside.</summary>
    internal IReadOnlyList<NameServerAddress> ConfiguredForwarders => _keptForwarders ?? _forwarders ?? [];

    /// <summary>
    /// Sets the listed forwarders and whether they are set aside. With none listed the server resolves from the
    /// root whatever the switch says.
    /// </summary>
    internal void SetForwarders(IReadOnlyList<NameServerAddress> forwarders, bool resolveFromRoot)
    {
        if (forwarders.Count == 0)
        {
            _forwarders = null;
            _keptForwarders = null;
        }
        else if (resolveFromRoot)
        {
            _forwarders = null;
            _keptForwarders = forwarders;
        }
        else
        {
            _forwarders = forwarders;
            _keptForwarders = null;
        }

        _resolveFromRoot = resolveFromRoot;
    }

    /// <summary>
    /// Asks one forwarder for the root's name servers, through the server's proxy and within its forwarder timeout,
    /// once. Every resolver answers that, and the question says nothing of what the house looks up. Throws when no
    /// answer comes.
    /// </summary>
    internal async Task ProbeForwarderAsync(NameServerAddress forwarder, CancellationToken cancellationToken)
    {
        DnsClient client = new(forwarder)
        {
            Proxy = _proxy,
            IPv6Mode = _ipv6Mode,
            Retries = 1,
            Timeout = _forwarderTimeout,
            Concurrency = 1,
        };

        DnsQuestionRecord question = new("", DnsResourceRecordType.NS, DnsClass.IN);
        await client.ResolveAsync(question, cancellationToken);
    }
}
