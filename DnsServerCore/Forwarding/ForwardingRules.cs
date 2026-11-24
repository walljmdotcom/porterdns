#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using DnsServerCore.Data;
using JMW.Database.Sqlite.Abstractions;
using Microsoft.Data.Sqlite;
using TechnitiumLibrary.Net;
using TechnitiumLibrary.Net.Dns;
using TechnitiumLibrary.Net.Dns.ResourceRecords;

namespace DnsServerCore.Forwarding;

internal sealed record ForwardingRuleRow(long Id, bool Enabled);

internal sealed record ForwardingRuleDomainRow(long RuleId, string Domain);

internal sealed record ForwardingRuleNetworkRow(long RuleId, string Network);

/// <param name="Protocol">A DnsTransportProtocol.</param>
internal sealed record ForwardingRuleForwarderRow(long RuleId, long Protocol, string Address, bool DnssecValidation);

[CommandDatabase(DatabaseName.Porter)]
internal static partial class ForwardingRuleCommands
{
    /// <summary>When the app's config was imported; no row before that.</summary>
    [DatabaseCommand("Sql/SelectForwardingRulesImport.sql")]
    public static partial IAsyncEnumerable<DateTimeOffset> SelectForwardingRulesImportAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/InsertForwardingRulesImport.sql")]
    public static partial IAsyncEnumerable<NoRows> InsertForwardingRulesImportAsync(
        SqliteConnection connection,
        DateTimeOffset importedAt,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/SelectForwardingRules.sql")]
    public static partial IAsyncEnumerable<ForwardingRuleRow> SelectForwardingRulesAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/SelectForwardingRuleDomains.sql")]
    public static partial IAsyncEnumerable<ForwardingRuleDomainRow> SelectForwardingRuleDomainsAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/SelectForwardingRuleNetworks.sql")]
    public static partial IAsyncEnumerable<ForwardingRuleNetworkRow> SelectForwardingRuleNetworksAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/SelectForwardingRuleForwarders.sql")]
    public static partial IAsyncEnumerable<ForwardingRuleForwarderRow> SelectForwardingRuleForwardersAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken
    );

    /// <summary>Deletes every rule, and with each its domains, networks, and forwarders.</summary>
    [DatabaseCommand("Sql/DeleteForwardingRules.sql")]
    public static partial IAsyncEnumerable<NoRows> DeleteForwardingRulesAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/InsertForwardingRule.sql")]
    public static partial IAsyncEnumerable<NoRows> InsertForwardingRuleAsync(
        SqliteConnection connection,
        long id,
        bool enabled,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/InsertForwardingRuleDomain.sql")]
    public static partial IAsyncEnumerable<NoRows> InsertForwardingRuleDomainAsync(
        SqliteConnection connection,
        long ruleId,
        long position,
        string domain,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/InsertForwardingRuleNetwork.sql")]
    public static partial IAsyncEnumerable<NoRows> InsertForwardingRuleNetworkAsync(
        SqliteConnection connection,
        long ruleId,
        long position,
        string network,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/InsertForwardingRuleForwarder.sql")]
    public static partial IAsyncEnumerable<NoRows> InsertForwardingRuleForwarderAsync(
        SqliteConnection connection,
        long ruleId,
        long position,
        long protocol,
        string address,
        bool dnssecValidation,
        CancellationToken cancellationToken
    );
}

/// <param name="Address">A name server address in the engine's form.</param>
/// <param name="DnssecValidation">Whether answers from this forwarder are validated.</param>
internal sealed record RuleForwarder(DnsTransportProtocol Protocol, string Address, bool DnssecValidation);

/// <summary>Names that go to forwarders of their own.</summary>
/// <param name="Id">The rule's place in the list, from 1.</param>
/// <param name="Domains">
/// Lower-case. A name matches itself and the names under it, <c>*.name</c> only the names under it, and <c>*</c>
/// every name the server doesn't serve itself.
/// </param>
/// <param name="Networks">The clients the rule is for; none means every client.</param>
internal sealed record ForwardingRule(
    long Id,
    bool Enabled,
    IReadOnlyList<string> Domains,
    IReadOnlyList<NetworkAddress> Networks,
    IReadOnlyList<RuleForwarder> Forwarders
);

/// <summary>
/// Forwarding by rule, which upstream had as the Advanced Forwarding app: a query for a listed name goes to that
/// rule's forwarders and not the server's own. A client is matched as the app matched it. Among the networks any
/// enabled rule names, the narrowest that holds the client picks which rules are in play, with a rule that names no
/// network counting as the widest. Among those, the rule with the longest matching domain wins. So a rule for one
/// network replaces the rules for everyone for the clients in it, and doesn't add to them.
/// </summary>
/// <remarks>
/// The rules live in porter.db. The first start takes them from the app's config when it is there: each of a
/// group's forwardings becomes a rule for the networks mapped to that group. The app's proxy per forwarder and its
/// AdGuard upstream files aren't carried over, and the log says so for each.
/// </remarks>
internal sealed class ForwardingRules
{
    public const string Everything = "*";

    private static readonly NetworkAddress EveryIPv4 = NetworkAddress.Parse("0.0.0.0/0");
    private static readonly NetworkAddress EveryIPv6 = NetworkAddress.Parse("::/0");

    private readonly SqliteDataSource _database;
    private readonly Func<string, bool> _servedHere;
    private volatile Compiled[] _compiled = [];
    private volatile IReadOnlyList<ForwardingRule> _rules = [];

    private ForwardingRules(SqliteDataSource database, Func<string, bool> servedHere)
    {
        _database = database;
        _servedHere = servedHere;
    }

    /// <summary>The rules in their list order.</summary>
    public IReadOnlyList<ForwardingRule> Rules => _rules;

    /// <param name="servedHere">Whether a name is one the server answers itself, which <c>*</c> never forwards.</param>
    /// <exception cref="InvalidDataException">The app's config is there and can't be read. Nothing was imported.
    /// </exception>
    public static async Task<ForwardingRules> OpenAsync(
        SqliteDataSource database,
        string? configFolder,
        LogManager log,
        Func<string, bool> servedHere,
        TimeProvider time,
        CancellationToken cancellationToken
    )
    {
        ForwardingRules rules = new(database, servedHere);

        bool imported;
        await using (SqliteConnection connection = await database.OpenConnectionAsync(cancellationToken))
        {
            imported = (await ForwardingRuleCommands.SelectForwardingRulesImportAsync(connection, cancellationToken)
                .ToListAsync(cancellationToken)).Count > 0;
        }

        if (!imported)
        {
            List<string> notes = [];
            List<ForwardingRule>? found = configFolder is null ? null : ReadAppConfig(configFolder, notes);
            await rules.SaveAsync(found ?? [], time.GetUtcNow(), cancellationToken);
            if (found is not null)
            {
                log.Write(
                    "Forwarding imported " + found.Count + " rules from the Advanced Forwarding app's config into "
                    + "porter.db. The config is no longer read."
                );
                foreach (string note in notes)
                    log.Write("Forwarding import: " + note);
            }

            return rules;
        }

        await rules.LoadAsync(cancellationToken);
        return rules;
    }

    /// <summary>Replaces every rule. Ids are given by place in the list.</summary>
    public Task SetAsync(IReadOnlyList<ForwardingRule> rules, CancellationToken cancellationToken) =>
        SaveAsync(rules, null, cancellationToken);

    /// <summary>
    /// The answer that sends a query to a rule's forwarders: no records, and the forwarders as FWD records in the
    /// authority, which the server then resolves through. Null when no rule is for this client and name.
    /// </summary>
    public DnsDatagram? Answer(DnsDatagram request, IPEndPoint remoteEP)
    {
        Compiled[] compiled = _compiled;
        if ((compiled.Length == 0) || !request.RecursionDesired || (request.Question.Count == 0))
            return null;

        IPAddress client = remoteEP.Address;
        if (client.IsIPv4MappedToIPv6)
            client = client.MapToIPv4();

        // The narrowest network that holds the client says which rules are in play.
        int narrowest = -1;
        NetworkAddress? network = null;
        foreach (Compiled rule in compiled)
        {
            NetworkAddress? holds = rule.NetworkOf(client);
            if ((holds is not null) && (holds.PrefixLength > narrowest))
            {
                narrowest = holds.PrefixLength;
                network = holds;
            }
        }

        if (network is null)
            return null;

        string name = request.Question[0].Name.ToLowerInvariant();
        Compiled? chosen = null;
        string? matched = null;
        foreach (Compiled rule in compiled)
        {
            if ((rule.NetworkOf(client)?.PrefixLength != narrowest) || (rule.Match(name) is not string domain))
                continue;

            // The longest domain wins, and a name wins over a wildcard of the same length.
            if ((matched is null) || (domain.Length > matched.Length)
                || ((domain.Length == matched.Length) && matched.StartsWith("*.", StringComparison.Ordinal)))
            {
                chosen = rule;
                matched = domain;
            }
        }

        if ((chosen is null) || ((matched == Everything) && _servedHere(name)))
            return null;

        // Answers cached for these clients are kept apart from the answers every other client gets.
        request.SetShadowEDnsClientSubnetOption(network, true);

        string qname = request.Question[0].Name;
        DnsResourceRecord[] authority =
        [
            .. chosen.Records.Select(
                record => new DnsResourceRecord(qname, DnsResourceRecordType.FWD, DnsClass.IN, 0, record)
            ),
        ];

        return new DnsDatagram(
            request.Identifier,
            true,
            request.OPCODE,
            false,
            false,
            request.RecursionDesired,
            true,
            false,
            false,
            DnsResponseCode.NoError,
            request.Question,
            null,
            authority
        );
    }

    private async Task LoadAsync(CancellationToken cancellationToken)
    {
        await using SqliteConnection connection = await _database.OpenConnectionAsync(cancellationToken);
        SqliteConnection c = connection;
        CancellationToken ct = cancellationToken;

        List<ForwardingRuleRow> rows = await ForwardingRuleCommands.SelectForwardingRulesAsync(c, ct).ToListAsync(ct);
        Dictionary<long, List<ForwardingRuleDomainRow>> domains = await RowGroups.ReadAsync(
            ForwardingRuleCommands.SelectForwardingRuleDomainsAsync(c, ct),
            static row => row.RuleId,
            ct
        );
        Dictionary<long, List<ForwardingRuleNetworkRow>> networks = await RowGroups.ReadAsync(
            ForwardingRuleCommands.SelectForwardingRuleNetworksAsync(c, ct),
            static row => row.RuleId,
            ct
        );
        Dictionary<long, List<ForwardingRuleForwarderRow>> forwarders = await RowGroups.ReadAsync(
            ForwardingRuleCommands.SelectForwardingRuleForwardersAsync(c, ct),
            static row => row.RuleId,
            ct
        );

        Use(
            [
                .. rows.Select(
                    row => new ForwardingRule(
                        row.Id,
                        row.Enabled,
                        [.. RowGroups.Of(domains, row.Id).Select(static d => d.Domain)],
                        [.. RowGroups.Of(networks, row.Id).Select(static n => NetworkAddress.Parse(n.Network))],
                        [
                            .. RowGroups.Of(forwarders, row.Id).Select(
                                static f => new RuleForwarder(
                                    (DnsTransportProtocol)f.Protocol,
                                    f.Address,
                                    f.DnssecValidation
                                )
                            ),
                        ]
                    )
                ),
            ]
        );
    }

    /// <param name="importedAt">Set to note, in the same transaction, that the app's config was looked for.</param>
    private async Task SaveAsync(
        IReadOnlyList<ForwardingRule> rules,
        DateTimeOffset? importedAt,
        CancellationToken cancellationToken
    )
    {
        List<ForwardingRule> numbered =
        [
            .. rules.Select(
                static (rule, i) => rule with
                {
                    Id = i + 1,
                    Domains =
                    [
                        .. rule.Domains.Select(static d => d.ToLowerInvariant()).Distinct(StringComparer.Ordinal),
                    ],
                }
            ),
        ];

        await using SqliteConnection connection = await _database.OpenConnectionAsync(cancellationToken);
        await DataStore.UseFullSyncAsync(connection, cancellationToken);
        await using SqliteTransaction transaction = connection.BeginTransaction();
        SqliteConnection c = connection;
        CancellationToken ct = cancellationToken;

        await ForwardingRuleCommands.DeleteForwardingRulesAsync(c, ct).ExecuteAsync(ct);
        foreach (ForwardingRule rule in numbered)
        {
            await ForwardingRuleCommands.InsertForwardingRuleAsync(c, rule.Id, rule.Enabled, ct).ExecuteAsync(ct);

            for (int i = 0; i < rule.Domains.Count; i++)
            {
                await ForwardingRuleCommands.InsertForwardingRuleDomainAsync(c, rule.Id, i, rule.Domains[i], ct)
                    .ExecuteAsync(ct);
            }

            for (int i = 0; i < rule.Networks.Count; i++)
            {
                string network = rule.Networks[i].ToString();
                await ForwardingRuleCommands.InsertForwardingRuleNetworkAsync(c, rule.Id, i, network, ct)
                    .ExecuteAsync(ct);
            }

            for (int i = 0; i < rule.Forwarders.Count; i++)
            {
                RuleForwarder forwarder = rule.Forwarders[i];
                await ForwardingRuleCommands.InsertForwardingRuleForwarderAsync(
                    c,
                    rule.Id,
                    i,
                    (long)forwarder.Protocol,
                    forwarder.Address,
                    forwarder.DnssecValidation,
                    ct
                ).ExecuteAsync(ct);
            }
        }

        if (importedAt is DateTimeOffset at)
            await ForwardingRuleCommands.InsertForwardingRulesImportAsync(c, at, ct).ExecuteAsync(ct);

        await transaction.CommitAsync(ct);
        Use(numbered);
    }

    private void Use(List<ForwardingRule> rules)
    {
        _rules = rules;
        _compiled = [.. rules.Where(static rule => rule.Enabled && (rule.Forwarders.Count > 0)).Select(Compiled.Of)];
    }

    /// <summary>
    /// The rules in the Advanced Forwarding app's config, found under apps by what the config holds. Null when no
    /// app's config is that one.
    /// </summary>
    private static List<ForwardingRule>? ReadAppConfig(string configFolder, List<string> notes)
    {
        string apps = Path.Combine(configFolder, "apps");
        if (!Directory.Exists(apps))
            return null;

        foreach (string folder in Directory.GetDirectories(apps).Order(StringComparer.Ordinal))
        {
            string file = Path.Combine(folder, "dnsApp.config");
            if (!File.Exists(file))
                continue;

            JsonDocument document;
            try
            {
                document = JsonDocument.Parse(
                    File.ReadAllText(file),
                    new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip }
                );
            }
            catch (JsonException)
            {
                // Another app's config, in a form of its own.
                continue;
            }

            using (document)
            {
                JsonElement root = document.RootElement;
                if ((root.ValueKind != JsonValueKind.Object)
                    || !root.TryGetProperty("forwarders", out JsonElement forwarders)
                    || !root.TryGetProperty("networkGroupMap", out JsonElement map)
                    || !root.TryGetProperty("groups", out JsonElement groups)
                    || (groups.ValueKind != JsonValueKind.Array))
                {
                    continue;
                }

                try
                {
                    return ReadAppRules(root, forwarders, map, groups, notes);
                }
                catch (Exception ex) when (ex is FormatException or InvalidOperationException or ArgumentException
                    or KeyNotFoundException)
                {
                    throw new InvalidDataException(
                        "Forwarding could not import '" + file + "' into porter.db: " + ex.Message
                        + " Fix or remove the file and start again.",
                        ex
                    );
                }
            }
        }

        return null;
    }

    private static List<ForwardingRule> ReadAppRules(
        JsonElement root,
        JsonElement forwarders,
        JsonElement map,
        JsonElement groups,
        List<string> notes
    )
    {
        bool appEnabled = !root.TryGetProperty("enableForwarding", out JsonElement on)
            || (on.ValueKind != JsonValueKind.False);

        // The app named its forwarders, and each name stood for some addresses over one protocol.
        Dictionary<string, List<RuleForwarder>> named = new(StringComparer.Ordinal);
        if (forwarders.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement forwarder in forwarders.EnumerateArray())
            {
                string name = forwarder.GetProperty("name").GetString() ?? "";
                DnsTransportProtocol protocol = forwarder.TryGetProperty("forwarderProtocol", out JsonElement p)
                    ? Enum.Parse<DnsTransportProtocol>(p.GetString() ?? "Udp", ignoreCase: true)
                    : DnsTransportProtocol.Udp;
                bool dnssec = forwarder.TryGetProperty("dnssecValidation", out JsonElement d)
                    && (d.ValueKind == JsonValueKind.True);

                if (forwarder.TryGetProperty("proxy", out JsonElement proxy)
                    && (proxy.ValueKind == JsonValueKind.String))
                {
                    notes.Add(
                        "The forwarder '" + name + "' went through the app's proxy '" + proxy.GetString()
                        + "'. Porter reaches every forwarder through the one proxy in Settings, so set that one."
                    );
                }

                named[name] =
                [
                    .. forwarder.GetProperty("forwarderAddresses").EnumerateArray().Select(
                        address => new RuleForwarder(
                            protocol,
                            NameServerAddress.Parse(address.GetString() ?? "", protocol).OriginalAddress,
                            dnssec
                        )
                    ),
                ];
            }
        }

        Dictionary<string, List<NetworkAddress>> networksOf = new(StringComparer.Ordinal);
        if (map.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty entry in map.EnumerateObject())
            {
                string group = entry.Value.GetString() ?? "";
                if (!networksOf.TryGetValue(group, out List<NetworkAddress>? networks))
                {
                    networks = [];
                    networksOf.Add(group, networks);
                }

                networks.Add(NetworkAddress.Parse(entry.Name));
            }
        }

        List<ForwardingRule> rules = [];
        foreach (JsonElement group in groups.EnumerateArray())
        {
            string name = group.GetProperty("name").GetString() ?? "";
            if (group.TryGetProperty("adguardUpstreams", out JsonElement upstreams)
                && (upstreams.ValueKind == JsonValueKind.Array) && (upstreams.GetArrayLength() > 0))
            {
                notes.Add(
                    "The group '" + name + "' also read " + upstreams.GetArrayLength() + " AdGuard upstream files. "
                    + "Those weren't imported, so add their names as rules."
                );
            }

            if (!networksOf.TryGetValue(name, out List<NetworkAddress>? mapped))
            {
                notes.Add(
                    "The group '" + name + "' had no network mapped to it, so no client used it. It was left behind."
                );
                continue;
            }

            // A group for every address is a rule for every client, which names no network.
            List<NetworkAddress> networks = mapped.All(static n => n.PrefixLength == 0) ? [] : mapped;
            bool enabled = appEnabled
                && (!group.TryGetProperty("enableForwarding", out JsonElement groupOn)
                    || (groupOn.ValueKind != JsonValueKind.False));

            if (!group.TryGetProperty("forwardings", out JsonElement forwardings)
                || (forwardings.ValueKind != JsonValueKind.Array))
            {
                continue;
            }

            foreach (JsonElement forwarding in forwardings.EnumerateArray())
            {
                List<RuleForwarder> to = [];
                foreach (JsonElement forwarderName in forwarding.GetProperty("forwarders").EnumerateArray())
                {
                    string wanted = forwarderName.GetString() ?? "";
                    if (!named.TryGetValue(wanted, out List<RuleForwarder>? addresses))
                        throw new FormatException("The forwarder '" + wanted + "' isn't defined.");

                    to.AddRange(addresses);
                }

                List<string> domains =
                [
                    .. forwarding.GetProperty("domains").EnumerateArray()
                        .Select(static d => (d.GetString() ?? "").Trim().ToLowerInvariant())
                        .Where(IsDomain),
                ];

                if ((domains.Count > 0) && (to.Count > 0))
                    rules.Add(new ForwardingRule(0, enabled, domains, networks, to));
            }
        }

        return rules;
    }

    /// <summary>Whether text is a rule's domain: <c>*</c>, a name, or <c>*.</c> and a name.</summary>
    public static bool IsDomain(string text)
    {
        if (text == Everything)
            return true;

        // The library takes a star as a label anywhere, and a rule takes one only in front.
        string name = text.StartsWith("*.", StringComparison.Ordinal) ? text[2..] : text;
        return (name.Length > 0) && !name.Contains('*') && DnsClient.IsDomainNameValid(name);
    }

    /// <summary>A rule made ready to match: its domains as a set, and its forwarders as the records to answer with.
    /// </summary>
    private sealed class Compiled
    {
        private readonly HashSet<string> _domains;
        private readonly IReadOnlyList<NetworkAddress> _networks;

        private Compiled(ForwardingRule rule)
        {
            _domains = new HashSet<string>(rule.Domains, StringComparer.Ordinal);
            _networks = rule.Networks;
            Records =
            [
                .. rule.Forwarders.Select(
                    static forwarder => new DnsForwarderRecordData(
                        forwarder.Protocol,
                        forwarder.Address,
                        forwarder.DnssecValidation,
                        DnsForwarderRecordProxyType.DefaultProxy,
                        null,
                        0,
                        null,
                        null,
                        0
                    )
                ),
            ];
        }

        public DnsForwarderRecordData[] Records { get; }

        public static Compiled Of(ForwardingRule rule) => new(rule);

        /// <summary>
        /// The narrowest of the rule's networks that holds the client, or every address of the client's kind for a
        /// rule that names no network. Null when the rule isn't for this client.
        /// </summary>
        public NetworkAddress? NetworkOf(IPAddress client)
        {
            if (_networks.Count == 0)
                return client.AddressFamily == AddressFamily.InterNetworkV6 ? EveryIPv6 : EveryIPv4;

            NetworkAddress? narrowest = null;
            foreach (NetworkAddress network in _networks)
            {
                if (!network.Contains(client))
                    continue;

                if ((narrowest is null) || (network.PrefixLength > narrowest.PrefixLength))
                    narrowest = network;
            }

            return narrowest;
        }

        /// <summary>The rule's domain that matches the name, the most specific first, or null.</summary>
        public string? Match(string name)
        {
            string domain = name;
            while (true)
            {
                if (_domains.Contains(domain))
                    return domain;

                int dot = domain.IndexOf('.', StringComparison.Ordinal);
                if (dot < 0)
                    return _domains.Contains(Everything) ? Everything : null;

                string parent = domain[(dot + 1)..];
                string wildcard = "*." + parent;
                if (_domains.Contains(wildcard))
                    return wildcard;

                domain = parent;
            }
        }
    }
}
