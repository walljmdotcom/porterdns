#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using DnsServerCore.Data;
using Microsoft.Data.Sqlite;
using TechnitiumLibrary.Net;

namespace DnsServerCore.Settings;

/// <summary>What the DNS server keeps: dns.config's settings and the encrypted DNS certificate.</summary>
internal sealed record StoredDnsSettings(
    ServerSettingsRow Server,
    List<EndPointRow> ListenEndPoints,
    List<NetworkRow> TransferNetworks,
    List<NetworkRow> NotifyNetworks,
    RecursionSettingsRow Recursion,
    List<AccessRow> RecursionAllowedFrom,
    CacheSettingsRow Cache,
    EncryptedDnsSettingsRow EncryptedDns,
    List<AccessRow> DnsTrustedProxies,
    RateLimitingSettingsRow RateLimiting,
    List<RateLimitRow> RateLimits,
    List<NetworkRow> RateLimitBypassNetworks,
    List<TsigKeyRow> TsigKeys,
    TuningSettingsRow Tuning,
    List<NetworkRow> Ipv4SourceNetworks,
    List<NetworkRow> Ipv6SourceNetworks,
    List<PortRow> UdpExcludedPorts,
    BlockingSettingsRow Blocking,
    List<NetworkRow> BlockingBypassNetworks,
    List<AddressRow> BlockingCustomAddresses,
    ForwardingSettingsRow Forwarding,
    List<ForwarderRow> Forwarders,
    List<ProxyBypassRow> ProxyBypass,
    QueryLoggingSettingsRow QueryLogging,
    StoredCertificate? Certificate
);

/// <summary>What the web service keeps: webservice.config's settings and the console's certificates.</summary>
internal sealed record StoredConsoleSettings(
    ConsoleSettingsRow Console,
    List<AddressRow> ListenAddresses,
    List<AccessRow> TrustedProxies,
    StoredCertificate? Certificate,
    StoredCertificate? SelfSignedCertificate
);

/// <summary>Every setting porter.db holds, read or written in one transaction.</summary>
internal sealed record StoredSettings(
    StoredDnsSettings Dns,
    StoredConsoleSettings Console,
    ServerLogSettingsRow ServerLog
)
{
    private const string ConsoleCertificate = "console";
    private const string ConsoleSelfSignedCertificate = "console-self-signed";
    private const string DnsCertificate = "dns";

    /// <summary>Reads every setting as of one commit.</summary>
    /// <returns>The settings, or null when porter.db holds none.</returns>
    /// <exception cref="InvalidDataException">porter.db holds only part of the settings.</exception>
    public static async Task<StoredSettings?> ReadAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken
    )
    {
        await using SqliteTransaction transaction = connection.BeginTransaction(deferred: true);
        SqliteConnection c = connection;
        CancellationToken ct = cancellationToken;

        SettingsRow? root = await SettingsCommands.SelectSettingsAsync(c, ct).FirstOrDefaultAsync(ct);
        ServerSettingsRow? server = await SettingsCommands.SelectServerSettingsAsync(c, ct).FirstOrDefaultAsync(ct);
        RecursionSettingsRow? recursion =
            await SettingsCommands.SelectRecursionSettingsAsync(c, ct).FirstOrDefaultAsync(ct);
        CacheSettingsRow? cache = await SettingsCommands.SelectCacheSettingsAsync(c, ct).FirstOrDefaultAsync(ct);
        EncryptedDnsSettingsRow? encrypted =
            await SettingsCommands.SelectEncryptedDnsSettingsAsync(c, ct).FirstOrDefaultAsync(ct);
        RateLimitingSettingsRow? rateLimiting =
            await SettingsCommands.SelectRateLimitingSettingsAsync(c, ct).FirstOrDefaultAsync(ct);
        TuningSettingsRow? tuning = await SettingsCommands.SelectTuningSettingsAsync(c, ct).FirstOrDefaultAsync(ct);
        BlockingSettingsRow? blocking =
            await SettingsCommands.SelectBlockingSettingsAsync(c, ct).FirstOrDefaultAsync(ct);
        ForwardingSettingsRow? forwarding =
            await SettingsCommands.SelectForwardingSettingsAsync(c, ct).FirstOrDefaultAsync(ct);
        QueryLoggingSettingsRow? queryLogging =
            await SettingsCommands.SelectQueryLoggingSettingsAsync(c, ct).FirstOrDefaultAsync(ct);
        ServerLogSettingsRow? serverLog =
            await SettingsCommands.SelectServerLogSettingsAsync(c, ct).FirstOrDefaultAsync(ct);
        ConsoleSettingsRow? console = await SettingsCommands.SelectConsoleSettingsAsync(c, ct).FirstOrDefaultAsync(ct);

        // The foreign keys keep every other row from outliving the settings row, and the migration engine's foreign key
        // check at open refuses a porter.db where they were turned off to make one.
        if (root is null)
            return null;

        Dictionary<string, CertificateRow> certificates =
            await SettingsCommands.SelectCertificatesAsync(c, ct)
                .ToDictionaryAsync(static row => row.Name, StringComparer.Ordinal, ct);

        StoredDnsSettings dns = new(
            server ?? throw Missing("server"),
            await SettingsCommands.SelectListenEndPointsAsync(c, ct).ToListAsync(ct),
            await SettingsCommands.SelectTransferNetworksAsync(c, ct).ToListAsync(ct),
            await SettingsCommands.SelectNotifyNetworksAsync(c, ct).ToListAsync(ct),
            recursion ?? throw Missing("recursion"),
            await SettingsCommands.SelectRecursionAllowedFromAsync(c, ct).ToListAsync(ct),
            cache ?? throw Missing("cache"),
            encrypted ?? throw Missing("encrypted DNS"),
            await SettingsCommands.SelectDnsTrustedProxiesAsync(c, ct).ToListAsync(ct),
            rateLimiting ?? throw Missing("rate limiting"),
            await SettingsCommands.SelectRateLimitsAsync(c, ct).ToListAsync(ct),
            await SettingsCommands.SelectRateLimitBypassNetworksAsync(c, ct).ToListAsync(ct),
            await SettingsCommands.SelectTsigKeysAsync(c, ct).ToListAsync(ct),
            tuning ?? throw Missing("tuning"),
            await SettingsCommands.SelectIpv4SourceNetworksAsync(c, ct).ToListAsync(ct),
            await SettingsCommands.SelectIpv6SourceNetworksAsync(c, ct).ToListAsync(ct),
            await SettingsCommands.SelectUdpExcludedPortsAsync(c, ct).ToListAsync(ct),
            blocking ?? throw Missing("blocking"),
            await SettingsCommands.SelectBlockingBypassNetworksAsync(c, ct).ToListAsync(ct),
            await SettingsCommands.SelectBlockingCustomAddressesAsync(c, ct).ToListAsync(ct),
            forwarding ?? throw Missing("forwarding"),
            await SettingsCommands.SelectForwardersAsync(c, ct).ToListAsync(ct),
            await SettingsCommands.SelectProxyBypassAsync(c, ct).ToListAsync(ct),
            queryLogging ?? throw Missing("query logging"),
            Certificate(certificates, DnsCertificate)
        );

        StoredConsoleSettings consoleSettings = new(
            console ?? throw Missing("console"),
            await SettingsCommands.SelectConsoleListenAddressesAsync(c, ct).ToListAsync(ct),
            await SettingsCommands.SelectConsoleTrustedProxiesAsync(c, ct).ToListAsync(ct),
            Certificate(certificates, ConsoleCertificate),
            Certificate(certificates, ConsoleSelfSignedCertificate)
        );

        return new StoredSettings(dns, consoleSettings, serverLog ?? throw Missing("server log"));
    }

    /// <summary>Replaces every setting porter.db holds with these, in one transaction.</summary>
    public async Task WriteAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        SqliteConnection c = connection;
        CancellationToken ct = cancellationToken;

        await DataStore.UseFullSyncAsync(c, ct);
        await using SqliteTransaction transaction = c.BeginTransaction();

        await SettingsCommands.DeleteSettingsAsync(c, ct).ExecuteAsync(ct);
        await SettingsCommands.InsertSettingsAsync(c, ct).ExecuteAsync(ct);

        await WriteDnsAsync(c, Dns, ct);
        await WriteConsoleAsync(c, Console, ct);

        ServerLogSettingsRow log = ServerLog;
        await SettingsCommands.InsertServerLogSettingsAsync(
            c,
            log.LoggingType,
            log.Folder,
            log.NoStackTrace,
            log.MaxLogFileDays,
            log.UseLocalTime,
            ct
        ).ExecuteAsync(ct);

        await transaction.CommitAsync(ct);
    }

    public static List<NetworkRow> Networks(IEnumerable<NetworkAddress>? networks) =>
        [.. (networks ?? []).Select(static (network, i) => new NetworkRow(i, network.Address, network.PrefixLength))];

    /// <returns>The networks, or null for none, as upstream's file readers give them.</returns>
    public static NetworkAddress[]? Networks(List<NetworkRow> rows) =>
        rows.Count == 0
            ? null
            : [.. rows.Select(static row => new NetworkAddress(row.Address, checked((byte)row.PrefixLength)))];

    public static NetworkAddress? Network(IPAddress? address, long? prefixLength) =>
        (address, prefixLength) switch
        {
            (IPAddress a, long length) => new NetworkAddress(a, checked((byte)length)),
            (null, null) => null,
            _ => throw new InvalidDataException("a network has an address or a prefix length but not both"),
        };

    public static List<AccessRow> AccessList(IEnumerable<NetworkAccessControl>? acl) =>
        [
            .. (acl ?? []).Select(
                static (entry, i) => new AccessRow(
                    i,
                    entry.NetworkAddress.Address,
                    entry.NetworkAddress.PrefixLength,
                    entry.Deny
                )
            ),
        ];

    /// <returns>The access list, or null for none, as upstream's file readers give it.</returns>
    public static NetworkAccessControl[]? AccessList(List<AccessRow> rows) =>
        rows.Count == 0
            ? null
            : [
                .. rows.Select(
                    static row => new NetworkAccessControl(row.Address, checked((byte)row.PrefixLength), row.Deny)
                ),
            ];

    /// <exception cref="InvalidDataException">The value isn't one of the enum's.</exception>
    public static T Enum<T>(long value, string what) where T : struct, Enum
    {
        T parsed = (T)System.Enum.ToObject(typeof(T), value);
        if (!System.Enum.IsDefined(parsed))
            throw new InvalidDataException("its " + what + " " + value + " isn't one the server knows");

        return parsed;
    }

    public static InvalidDataException Damaged(string what) =>
        new("porter.db's settings are damaged: " + what + ". The server won't start on them; restore porter.db.");

    private static InvalidDataException Missing(string section) => Damaged("it has no " + section + " settings");

    private static StoredCertificate? Certificate(Dictionary<string, CertificateRow> rows, string name) =>
        rows.TryGetValue(name, out CertificateRow? row)
            ? new StoredCertificate(row.Pkcs12, row.SourceModifiedAt)
            : null;

    private static async Task WriteCertificateAsync(
        SqliteConnection connection,
        string name,
        StoredCertificate? certificate,
        CancellationToken cancellationToken
    )
    {
        if (certificate is null)
            return;

        await SettingsCommands.InsertCertificateAsync(
            connection,
            name,
            certificate.Pkcs12,
            certificate.SourceModifiedAt,
            cancellationToken
        ).ExecuteAsync(cancellationToken);
    }

    private static async Task WriteDnsAsync(SqliteConnection c, StoredDnsSettings dns, CancellationToken ct)
    {
        ServerSettingsRow server = dns.Server;
        await SettingsCommands.InsertServerSettingsAsync(
            c,
            server.ServerDomain,
            server.Ipv6Mode,
            server.UdpPayloadSize,
            server.DefaultRecordTtl,
            server.DefaultNsRecordTtl,
            server.DefaultSoaRecordTtl,
            server.ResponsiblePerson,
            server.UseSoaSerialDateScheme,
            server.MinSoaRefresh,
            server.MinSoaRetry,
            ct
        ).ExecuteAsync(ct);

        foreach (EndPointRow row in dns.ListenEndPoints)
        {
            await SettingsCommands.InsertListenEndPointAsync(c, row.Position, row.Address, row.Port, ct)
                .ExecuteAsync(ct);
        }

        foreach (NetworkRow row in dns.TransferNetworks)
        {
            await SettingsCommands.InsertTransferNetworkAsync(c, row.Position, row.Address, row.PrefixLength, ct)
                .ExecuteAsync(ct);
        }

        foreach (NetworkRow row in dns.NotifyNetworks)
        {
            await SettingsCommands.InsertNotifyNetworkAsync(c, row.Position, row.Address, row.PrefixLength, ct)
                .ExecuteAsync(ct);
        }

        RecursionSettingsRow recursion = dns.Recursion;
        await SettingsCommands.InsertRecursionSettingsAsync(
            c,
            recursion.Mode,
            recursion.DnssecValidation,
            recursion.QnameMinimization,
            recursion.RandomizeName,
            recursion.LocallyServedZones,
            recursion.Retries,
            recursion.TimeoutMs,
            recursion.Concurrency,
            recursion.MaxStackCount,
            ct
        ).ExecuteAsync(ct);

        foreach (AccessRow row in dns.RecursionAllowedFrom)
        {
            await SettingsCommands.InsertRecursionAllowedFromAsync(
                c,
                row.Position,
                row.Address,
                row.PrefixLength,
                row.Deny,
                ct
            ).ExecuteAsync(ct);
        }

        CacheSettingsRow cache = dns.Cache;
        await SettingsCommands.InsertCacheSettingsAsync(
            c,
            cache.SaveToDisk,
            cache.ServeStale,
            cache.ServeStaleTtl,
            cache.ServeStaleAnswerTtl,
            cache.ServeStaleResetTtl,
            cache.ServeStaleMaxWaitMs,
            cache.MaximumEntries,
            cache.MinimumRecordTtl,
            cache.MaximumRecordTtl,
            cache.NegativeRecordTtl,
            cache.FailureRecordTtl,
            cache.Prefetch,
            cache.PrefetchEligibility,
            cache.PrefetchTrigger,
            ct
        ).ExecuteAsync(ct);

        EncryptedDnsSettingsRow e = dns.EncryptedDns;
        await SettingsCommands.InsertEncryptedDnsSettingsAsync(
            c,
            e.Dot,
            e.DotPort,
            e.Doh,
            e.DohPort,
            e.Doh3,
            e.Doq,
            e.DoqPort,
            e.PlainHttpDoh,
            e.PlainHttpDohPort,
            e.PlainHttpDohUnixSocketEnabled,
            e.PlainHttpDohUnixSocket,
            e.DohUnixSocketEnabled,
            e.DohUnixSocket,
            e.DohHelpRedirect,
            e.ProxyProtocolUdp,
            e.ProxyProtocolUdpPort,
            e.ProxyProtocolTcp,
            e.ProxyProtocolTcpPort,
            e.ClientSubnetFromProxies,
            e.CertificatePath,
            e.CertificatePassword,
            e.RealIpHeader,
            ct
        ).ExecuteAsync(ct);

        foreach (AccessRow row in dns.DnsTrustedProxies)
        {
            await SettingsCommands.InsertDnsTrustedProxyAsync(
                c,
                row.Position,
                row.Address,
                row.PrefixLength,
                row.Deny,
                ct
            ).ExecuteAsync(ct);
        }

        await SettingsCommands.InsertRateLimitingSettingsAsync(
            c,
            dns.RateLimiting.SampleMinutes,
            dns.RateLimiting.UdpTruncationPercent,
            ct
        ).ExecuteAsync(ct);

        foreach (RateLimitRow row in dns.RateLimits)
        {
            await SettingsCommands.InsertRateLimitAsync(
                c,
                row.Family,
                row.Position,
                row.PrefixLength,
                row.UdpPerMinute,
                row.TcpPerMinute,
                ct
            ).ExecuteAsync(ct);
        }

        foreach (NetworkRow row in dns.RateLimitBypassNetworks)
        {
            await SettingsCommands.InsertRateLimitBypassNetworkAsync(c, row.Position, row.Address, row.PrefixLength, ct)
                .ExecuteAsync(ct);
        }

        foreach (TsigKeyRow row in dns.TsigKeys)
        {
            await SettingsCommands.InsertTsigKeyAsync(c, row.Position, row.Name, row.Secret, row.Algorithm, ct)
                .ExecuteAsync(ct);
        }

        TuningSettingsRow t = dns.Tuning;
        await SettingsCommands.InsertTuningSettingsAsync(
            c,
            t.UdpSocketPool,
            t.ClientTimeoutMs,
            t.TcpSendTimeoutMs,
            t.TcpReceiveTimeoutMs,
            t.QuicIdleTimeoutMs,
            t.QuicMaxInboundStreams,
            t.ListenBacklog,
            t.UdpSendBufferKb,
            t.UdpReceiveBufferKb,
            t.MaxConcurrentResolutionsPerCore,
            t.ClientSubnet,
            t.ClientSubnetIpv4PrefixLength,
            t.ClientSubnetIpv6PrefixLength,
            t.ClientSubnetIpv4OverrideAddress,
            t.ClientSubnetIpv4OverridePrefixLength,
            t.ClientSubnetIpv6OverrideAddress,
            t.ClientSubnetIpv6OverridePrefixLength,
            ct
        ).ExecuteAsync(ct);

        foreach (NetworkRow row in dns.Ipv4SourceNetworks)
        {
            await SettingsCommands.InsertIpv4SourceNetworkAsync(c, row.Position, row.Address, row.PrefixLength, ct)
                .ExecuteAsync(ct);
        }

        foreach (NetworkRow row in dns.Ipv6SourceNetworks)
        {
            await SettingsCommands.InsertIpv6SourceNetworkAsync(c, row.Position, row.Address, row.PrefixLength, ct)
                .ExecuteAsync(ct);
        }

        foreach (PortRow row in dns.UdpExcludedPorts)
            await SettingsCommands.InsertUdpExcludedPortAsync(c, row.Position, row.Port, ct).ExecuteAsync(ct);

        BlockingSettingsRow blocking = dns.Blocking;
        await SettingsCommands.InsertBlockingSettingsAsync(
            c,
            blocking.Enabled,
            blocking.AllowTxtReport,
            blocking.Type,
            blocking.AnswerTtl,
            ct
        ).ExecuteAsync(ct);

        foreach (NetworkRow row in dns.BlockingBypassNetworks)
        {
            await SettingsCommands.InsertBlockingBypassNetworkAsync(c, row.Position, row.Address, row.PrefixLength, ct)
                .ExecuteAsync(ct);
        }

        foreach (AddressRow row in dns.BlockingCustomAddresses)
            await SettingsCommands.InsertBlockingCustomAddressAsync(c, row.Position, row.Address, ct).ExecuteAsync(ct);

        ForwardingSettingsRow f = dns.Forwarding;
        await SettingsCommands.InsertForwardingSettingsAsync(
            c,
            f.Concurrent,
            f.Retries,
            f.TimeoutMs,
            f.Concurrency,
            f.ProxyType,
            f.ProxyAddress,
            f.ProxyPort,
            f.ProxyUsername,
            f.ProxyPassword,
            f.ResolveFromRoot,
            ct
        ).ExecuteAsync(ct);

        foreach (ForwarderRow row in dns.Forwarders)
        {
            await SettingsCommands.InsertForwarderAsync(c, row.Position, row.Protocol, row.Address, ct)
                .ExecuteAsync(ct);
        }

        foreach (ProxyBypassRow row in dns.ProxyBypass)
            await SettingsCommands.InsertProxyBypassAsync(c, row.Position, row.Value, ct).ExecuteAsync(ct);

        QueryLoggingSettingsRow logging = dns.QueryLogging;
        await SettingsCommands.InsertQueryLoggingSettingsAsync(
            c,
            logging.LogResolverErrors,
            logging.LogQueries,
            logging.InMemoryStats,
            logging.MaxStatFileDays,
            ct
        ).ExecuteAsync(ct);

        await WriteCertificateAsync(c, DnsCertificate, dns.Certificate, ct);
    }

    private static async Task WriteConsoleAsync(SqliteConnection c, StoredConsoleSettings console, CancellationToken ct)
    {
        ConsoleSettingsRow row = console.Console;
        await SettingsCommands.InsertConsoleSettingsAsync(
            c,
            row.HttpPort,
            row.HttpsPort,
            row.HttpUnixSocketEnabled,
            row.HttpUnixSocket,
            row.HttpsUnixSocketEnabled,
            row.HttpsUnixSocket,
            row.Https,
            row.Http3,
            row.RedirectHttp,
            row.SelfSigned,
            row.CertificatePath,
            row.CertificatePassword,
            row.RealIpHeader,
            row.FrameAncestors,
            ct
        ).ExecuteAsync(ct);

        foreach (AddressRow address in console.ListenAddresses)
        {
            await SettingsCommands.InsertConsoleListenAddressAsync(c, address.Position, address.Address, ct)
                .ExecuteAsync(ct);
        }

        foreach (AccessRow proxy in console.TrustedProxies)
        {
            await SettingsCommands.InsertConsoleTrustedProxyAsync(
                c,
                proxy.Position,
                proxy.Address,
                proxy.PrefixLength,
                proxy.Deny,
                ct
            ).ExecuteAsync(ct);
        }

        await WriteCertificateAsync(c, ConsoleCertificate, console.Certificate, ct);
        await WriteCertificateAsync(c, ConsoleSelfSignedCertificate, console.SelfSignedCertificate, ct);
    }
}
