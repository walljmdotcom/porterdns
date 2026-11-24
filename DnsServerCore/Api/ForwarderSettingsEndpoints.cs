#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using DnsServerCore.Dns;
using DnsServerCore.Forwarding;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using TechnitiumLibrary.Net;
using TechnitiumLibrary.Net.Dns;
using TechnitiumLibrary.Net.Proxy;

namespace DnsServerCore.Api;

/// <param name="Protocol">udp, tcp, tls, https, or quic.</param>
/// <param name="Address">A name server address in the engine's form.</param>
internal sealed record ForwarderResponse(string Protocol, string Address);

internal sealed record ForwarderRequest(string? Protocol, string? Address);

/// <param name="Type">none, http, or socks5.</param>
/// <param name="PasswordSet">Whether a password is stored; the password itself is never sent.</param>
/// <param name="Bypass">Hosts and networks reached without the proxy.</param>
internal sealed record ForwarderProxyResponse(
    string Type,
    string? Address,
    int? Port,
    string? Username,
    bool PasswordSet,
    IReadOnlyList<string> Bypass
);

/// <param name="Password">Null keeps the stored password while the username stays; empty clears it.</param>
internal sealed record ForwarderProxyRequest(
    string? Type,
    string? Address,
    int? Port,
    string? Username,
    string? Password,
    IReadOnlyList<string?>? Bypass
);

/// <param name="ResolveFromRoot">
/// True when names are resolved from the root servers: the switch is on, or no forwarder is listed.
/// </param>
/// <param name="Concurrency">How many forwarders are asked at once; 1 asks them in turn.</param>
internal sealed record ForwarderSettingsResponse(
    IReadOnlyList<ForwarderResponse> Forwarders,
    bool ResolveFromRoot,
    int Retries,
    int TimeoutMs,
    int Concurrency,
    ForwarderProxyResponse Proxy
);

internal sealed record ForwarderSettingsRequest(
    IReadOnlyList<ForwarderRequest?>? Forwarders,
    bool? ResolveFromRoot,
    int? Retries,
    int? TimeoutMs,
    int? Concurrency,
    ForwarderProxyRequest? Proxy
);

/// <param name="Status">up, down, or untested.</param>
internal sealed record ForwarderHealthResponse(
    string Protocol,
    string Address,
    ForwarderStatus Status,
    double? LatencyMs,
    DateTime? LastFailureAt,
    string? LastError
);

internal sealed record ForwardingRuleForwarderResponse(string Protocol, string Address, bool DnssecValidation);

internal sealed record ForwardingRuleForwarderRequest(string? Protocol, string? Address, bool? DnssecValidation);

/// <summary>Names that go to forwarders of their own.</summary>
/// <param name="Id">The rule's place in the list, from 1.</param>
/// <param name="Domains">A name with the names under it, <c>*.name</c> for only those under it, or <c>*</c>.</param>
/// <param name="Networks">The clients the rule is for; empty means every client.</param>
internal sealed record ForwardingRuleResponse(
    long Id,
    bool Enabled,
    IReadOnlyList<string> Domains,
    IReadOnlyList<string> Networks,
    IReadOnlyList<ForwardingRuleForwarderResponse> Forwarders
);

/// <param name="Enabled">True unless given.</param>
/// <param name="Networks">Empty unless given.</param>
internal sealed record ForwardingRuleRequest(
    bool? Enabled,
    IReadOnlyList<string?>? Domains,
    IReadOnlyList<string?>? Networks,
    IReadOnlyList<ForwardingRuleForwarderRequest?>? Forwarders
);

/// <summary>A well-known resolver, with the addresses to list for each protocol it serves.</summary>
internal sealed record ForwarderPresetResponse(
    string Name,
    string Description,
    IReadOnlyList<string> Udp,
    IReadOnlyList<string> Tls,
    IReadOnlyList<string> Https,
    IReadOnlyList<string> Quic
);

/// <summary>
/// /api/v1/settings/forwarders: the resolvers the server asks, each over its own protocol, the switch that sets
/// them aside to resolve from the root servers, how hard it tries, and the proxy it reaches them through. Health
/// says whether each one answers, and presets list well-known resolvers.
/// </summary>
internal sealed class ForwarderSettingsEndpoints
{
    private static readonly (string Name, DnsTransportProtocol Protocol)[] Protocols =
    [
        ("udp", DnsTransportProtocol.Udp),
        ("tcp", DnsTransportProtocol.Tcp),
        ("tls", DnsTransportProtocol.Tls),
        ("https", DnsTransportProtocol.Https),
        ("quic", DnsTransportProtocol.Quic),
    ];

    private static readonly ForwarderPresetResponse[] Presets =
    [
        new(
            "Cloudflare",
            "Fast, and keeps no record of who asked.",
            ["1.1.1.1", "1.0.0.1"],
            ["cloudflare-dns.com (1.1.1.1:853)", "cloudflare-dns.com (1.0.0.1:853)"],
            ["https://cloudflare-dns.com/dns-query (1.1.1.1)", "https://cloudflare-dns.com/dns-query (1.0.0.1)"],
            []
        ),
        new(
            "Quad9",
            "Refuses names known to serve malware.",
            ["9.9.9.9", "149.112.112.112"],
            ["dns.quad9.net (9.9.9.9:853)", "dns.quad9.net (149.112.112.112:853)"],
            ["https://dns.quad9.net/dns-query (9.9.9.9)", "https://dns.quad9.net/dns-query (149.112.112.112)"],
            []
        ),
        new(
            "Google",
            "Google Public DNS.",
            ["8.8.8.8", "8.8.4.4"],
            ["dns.google (8.8.8.8:853)", "dns.google (8.8.4.4:853)"],
            ["https://dns.google/dns-query (8.8.8.8)", "https://dns.google/dns-query (8.8.4.4)"],
            []
        ),
        new(
            "AdGuard DNS",
            "Blocks ads and trackers itself, before Porter's own lists.",
            ["94.140.14.14", "94.140.15.15"],
            ["dns.adguard-dns.com (94.140.14.14:853)", "dns.adguard-dns.com (94.140.15.15:853)"],
            [
                "https://dns.adguard-dns.com/dns-query (94.140.14.14)",
                "https://dns.adguard-dns.com/dns-query (94.140.15.15)",
            ],
            ["dns.adguard-dns.com (94.140.14.14:853)", "dns.adguard-dns.com (94.140.15.15:853)"]
        ),
    ];

    private readonly SettingsStore _store;

    private ForwarderSettingsEndpoints(SettingsStore store)
    {
        _store = store;
    }

    public static void Map(RouteGroupBuilder settings, SettingsStore store)
    {
        ForwarderSettingsEndpoints endpoints = new(store);
        settings.MapGet("/forwarders", endpoints.Get);
        settings.MapPut("/forwarders", endpoints.ReplaceAsync);
        settings.MapGet("/forwarders/health", endpoints.Health);
        settings.MapGet("/forwarders/rules", endpoints.GetRules);
        settings.MapPut("/forwarders/rules", endpoints.ReplaceRulesAsync);
        settings.MapGet(
            "/forwarders/presets",
            static () => ApiJson.Ok(new ItemsResponse<ForwarderPresetResponse>(Presets))
        );
    }

    private IResult Get() => ApiJson.Ok(Describe(_store.Server));

    private IResult Health() =>
        ApiJson.Ok(
            new ItemsResponse<ForwarderHealthResponse>(
                [
                    .. _store.Host.ForwarderHealth.Views().Select(
                        static view => new ForwarderHealthResponse(
                            ProtocolName(view.Forwarder.Protocol),
                            view.Forwarder.OriginalAddress,
                            view.Status,
                            view.LatencyMs is double ms ? Math.Round(ms, 1) : null,
                            view.LastFailureAt,
                            view.LastError
                        )
                    ),
                ]
            )
        );

    private async Task<IResult> ReplaceAsync(HttpContext context, CancellationToken cancellationToken)
    {
        ForwarderSettingsRequest body = await ApiJson.ReadBodyAsync<ForwarderSettingsRequest>(
            context.Request,
            cancellationToken
        );

        await _store.Gate.WaitAsync(cancellationToken);
        try
        {
            DnsServer server = _store.Server;
            FieldErrors errors = new();

            List<NameServerAddress> forwarders = ReadForwarders(body.Forwarders, errors);
            bool resolveFromRoot = errors.Flag(body.ResolveFromRoot, "resolveFromRoot");
            int retries = errors.Number(body.Retries, "retries", 1, 10);
            int timeoutMs = errors.Number(body.TimeoutMs, "timeoutMs", 1000, 10000);
            int concurrency = errors.Number(body.Concurrency, "concurrency", 1, 10);
            NetProxy? proxy = ReadProxy(body.Proxy, server.Proxy, errors);

            if (!errors.Any && !resolveFromRoot && (forwarders.Count == 0))
                errors.Add("forwarders", "List a forwarder, or turn on resolving from the root servers.");

            if (errors.Any)
                return errors.ToProblem();

            server.SetForwarders(forwarders, resolveFromRoot);
            server.ForwarderRetries = retries;
            server.ForwarderTimeout = timeoutMs;
            server.ForwarderConcurrency = concurrency;
            server.ConcurrentForwarding = concurrency > 1;
            server.Proxy = proxy;

            await _store.SavedAsync(context, "Forwarder");

            // The answer doesn't wait on the forwarders. Their health catches up a moment later.
            _ = _store.Host.ForwarderHealth.CheckAsync(CancellationToken.None);
            return ApiJson.Ok(Describe(server));
        }
        finally
        {
            _store.Gate.Release();
        }
    }

    private IResult GetRules() => ApiJson.Ok(DescribeRules(_store.Host.ForwardingRules.Rules));

    /// <summary>Replaces every rule with the list sent, in its order.</summary>
    private async Task<IResult> ReplaceRulesAsync(HttpContext context, CancellationToken cancellationToken)
    {
        ItemsResponse<ForwardingRuleRequest?> body =
            await ApiJson.ReadBodyAsync<ItemsResponse<ForwardingRuleRequest?>>(context.Request, cancellationToken);

        await _store.Gate.WaitAsync(cancellationToken);
        try
        {
            FieldErrors errors = new();
            List<ForwardingRule> rules = [];
            IReadOnlyList<ForwardingRuleRequest?>? items = body.Items;
            if (items is null)
                errors.Add("items", FieldErrors.Required);
            else if (items.Count > FieldErrors.MaxListLength)
                errors.Add("items", "List at most 255 rules.");

            for (int i = 0; (items is not null) && !errors.Has("items") && (i < items.Count); i++)
            {
                string field = "items[" + i + "]";
                ForwardingRuleRequest? item = items[i];

                List<string> domains = errors.List(
                    item?.Domains,
                    field + ".domains",
                    static (string text, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out string? domain) =>
                    {
                        domain = text.TrimEnd('.').ToLowerInvariant();
                        return ForwardingRules.IsDomain(domain);
                    },
                    "isn't a domain name, *.name, or *."
                );
                if (!errors.Has(field + ".domains") && (domains.Count == 0))
                    errors.Add(field + ".domains", "List at least one domain, or * for every name.");

                List<NetworkAddress> networks = errors.Networks(item?.Networks ?? [], field + ".networks");

                List<RuleForwarder> forwarders = [];
                IReadOnlyList<ForwardingRuleForwarderRequest?> to = item?.Forwarders ?? [];
                if (to.Count == 0)
                    errors.Add(field + ".forwarders", "List at least one forwarder.");

                for (int f = 0; f < to.Count; f++)
                {
                    string at = field + ".forwarders[" + f + "]";
                    int protocol = Array.FindIndex(Protocols, entry => entry.Name == to[f]?.Protocol);
                    string address = to[f]?.Address?.Trim() ?? "";
                    if (protocol < 0)
                    {
                        errors.Add(at + ".protocol", "Must be udp, tcp, tls, https, or quic.");
                        continue;
                    }

                    DnsTransportProtocol over = Protocols[protocol].Protocol;
                    if (!ApiNameServer.TryParse(address, over, out NameServerAddress? server))
                    {
                        errors.Add(at + ".address", "Enter an address such as 9.9.9.9, a host name, or an https:// URL.");
                        continue;
                    }

                    bool dnssec = to[f]?.DnssecValidation ?? false;
                    forwarders.Add(new RuleForwarder(server.Protocol, server.OriginalAddress, dnssec));
                }

                rules.Add(new ForwardingRule(0, item?.Enabled ?? true, domains, networks, forwarders));
            }

            if (errors.Any)
                return errors.ToProblem();

            await _store.Host.ForwardingRules.SetAsync(rules, cancellationToken);
            _store.Logged(context, "Forwarding rule");
            return ApiJson.Ok(DescribeRules(_store.Host.ForwardingRules.Rules));
        }
        finally
        {
            _store.Gate.Release();
        }
    }

    private static ItemsResponse<ForwardingRuleResponse> DescribeRules(IReadOnlyList<ForwardingRule> rules) =>
        new(
            [
                .. rules.Select(
                    static rule => new ForwardingRuleResponse(
                        rule.Id,
                        rule.Enabled,
                        rule.Domains,
                        [.. rule.Networks.Select(static network => network.ToString())],
                        [
                            .. rule.Forwarders.Select(
                                static f => new ForwardingRuleForwarderResponse(
                                    ProtocolName(f.Protocol),
                                    f.Address,
                                    f.DnssecValidation
                                )
                            ),
                        ]
                    )
                ),
            ]
        );

    private static List<NameServerAddress> ReadForwarders(IReadOnlyList<ForwarderRequest?>? items, FieldErrors errors)
    {
        List<NameServerAddress> forwarders = [];
        if (items is null)
        {
            errors.Add("forwarders", FieldErrors.Required);
            return forwarders;
        }

        if (items.Count > FieldErrors.MaxListLength)
        {
            errors.Add("forwarders", "List at most 255 forwarders.");
            return forwarders;
        }

        for (int i = 0; i < items.Count; i++)
        {
            string field = "forwarders[" + i + "]";
            ForwarderRequest? item = items[i];
            int protocol = Array.FindIndex(Protocols, entry => entry.Name == item?.Protocol);
            if (protocol < 0)
            {
                errors.Add(field + ".protocol", "Must be udp, tcp, tls, https, or quic.");
                continue;
            }

            string address = item?.Address?.Trim() ?? "";
            if (address.Length == 0)
                errors.Add(field + ".address", FieldErrors.Required);
            else if (ApiNameServer.TryParse(address, Protocols[protocol].Protocol, out NameServerAddress? forwarder))
                forwarders.Add(forwarder);
            else
                errors.Add(field + ".address", "Enter an address such as 9.9.9.9, a host name, or an https:// URL.");
        }

        return forwarders;
    }

    /// <summary>The proxy the body asks for, or null for none. An error leaves the stored one in place.</summary>
    private static NetProxy? ReadProxy(ForwarderProxyRequest? body, NetProxy? stored, FieldErrors errors)
    {
        NetProxyType type;
        switch (body?.Type)
        {
            case "none":
                return null;

            case "http":
                type = NetProxyType.Http;
                break;

            case "socks5":
                type = NetProxyType.Socks5;
                break;

            default:
                errors.Add("proxy.type", body?.Type is null ? FieldErrors.Required : "Must be none, http, or socks5.");
                return stored;
        }

        string address = body.Address?.Trim() ?? "";
        if (address.Length == 0)
            errors.Add("proxy.address", FieldErrors.Required);
        else if (address.Length > FieldErrors.MaxTextLength)
            errors.Add("proxy.address", "Can hold at most 255 characters.");

        int port = errors.Number(body.Port, "proxy.port", 1, ushort.MaxValue);

        NetworkCredential? credential = null;
        string username = body.Username?.Trim() ?? "";
        if (username.Length > 0)
        {
            // A password that isn't sent stays, while the account it belongs to does.
            string? kept = stored?.Credential?.UserName == username ? stored.Credential.Password : null;
            credential = new NetworkCredential(username, body.Password ?? kept ?? "");
        }

        List<NetProxyBypassItem> bypass = errors.List(
            body.Bypass,
            "proxy.bypass",
            static (string text, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out NetProxyBypassItem? item) =>
            {
                try
                {
                    item = new NetProxyBypassItem(text);
                    return true;
                }
                catch (Exception ex) when (ex is ArgumentException or FormatException)
                {
                    item = null;
                    return false;
                }
            },
            "isn't a host name, an address, or a network."
        );

        if (errors.Any)
            return stored;

        NetProxy proxy = NetProxy.CreateProxy(type, address, port, credential);
        proxy.BypassList = bypass;
        return proxy;
    }

    private static ForwarderSettingsResponse Describe(DnsServer server)
    {
        IReadOnlyList<NameServerAddress> forwarders = server.ConfiguredForwarders;
        NetProxy? proxy = server.Proxy;

        return new ForwarderSettingsResponse(
            [.. forwarders.Select(static f => new ForwarderResponse(ProtocolName(f.Protocol), f.OriginalAddress))],
            server.ResolveFromRoot || (forwarders.Count == 0),
            server.ForwarderRetries,
            server.ForwarderTimeout,
            server.ConcurrentForwarding ? server.ForwarderConcurrency : 1,
            proxy is null
                ? new ForwarderProxyResponse("none", null, null, null, false, [])
                : new ForwarderProxyResponse(
                    JsonNamingPolicy.CamelCase.ConvertName(proxy.Type.ToString()),
                    proxy.Address,
                    proxy.Port,
                    proxy.Credential?.UserName,
                    !string.IsNullOrEmpty(proxy.Credential?.Password),
                    [.. (proxy.BypassList ?? []).Select(static item => item.Value)]
                )
        );
    }

    private static string ProtocolName(DnsTransportProtocol protocol) =>
        JsonNamingPolicy.CamelCase.ConvertName(protocol.ToString());
}
