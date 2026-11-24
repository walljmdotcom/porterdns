#nullable enable

using System;
using System.Collections.Generic;
using System.Net;
using System.Threading;
using DnsServerCore.Data;
using JMW.Database.Sqlite.Abstractions;
using Microsoft.Data.Sqlite;

namespace DnsServerCore.Settings;

internal sealed record SettingsRow(long Id);

/// <param name="Ipv6Mode">An <see cref="TechnitiumLibrary.Net.Dns.IPv6Mode"/>.</param>
internal sealed record ServerSettingsRow(
    string ServerDomain,
    long Ipv6Mode,
    long UdpPayloadSize,
    long DefaultRecordTtl,
    long DefaultNsRecordTtl,
    long DefaultSoaRecordTtl,
    string? ResponsiblePerson,
    bool UseSoaSerialDateScheme,
    long MinSoaRefresh,
    long MinSoaRetry
);

/// <param name="Mode">A <see cref="Dns.DnsServerRecursion"/>.</param>
internal sealed record RecursionSettingsRow(
    long Mode,
    bool DnssecValidation,
    bool QnameMinimization,
    bool RandomizeName,
    bool LocallyServedZones,
    long Retries,
    long TimeoutMs,
    long Concurrency,
    long MaxStackCount
);

internal sealed record CacheSettingsRow(
    bool SaveToDisk,
    bool ServeStale,
    long ServeStaleTtl,
    long ServeStaleAnswerTtl,
    long ServeStaleResetTtl,
    long ServeStaleMaxWaitMs,
    long MaximumEntries,
    long MinimumRecordTtl,
    long MaximumRecordTtl,
    long NegativeRecordTtl,
    long FailureRecordTtl,
    bool Prefetch,
    long PrefetchEligibility,
    long PrefetchTrigger
);

internal sealed record EncryptedDnsSettingsRow(
    bool Dot,
    long DotPort,
    bool Doh,
    long DohPort,
    bool Doh3,
    bool Doq,
    long DoqPort,
    bool PlainHttpDoh,
    long PlainHttpDohPort,
    bool PlainHttpDohUnixSocketEnabled,
    string? PlainHttpDohUnixSocket,
    bool DohUnixSocketEnabled,
    string? DohUnixSocket,
    bool DohHelpRedirect,
    bool ProxyProtocolUdp,
    long ProxyProtocolUdpPort,
    bool ProxyProtocolTcp,
    long ProxyProtocolTcpPort,
    bool ClientSubnetFromProxies,
    string? CertificatePath,
    string? CertificatePassword,
    string RealIpHeader
);

internal sealed record RateLimitingSettingsRow(long SampleMinutes, long UdpTruncationPercent);

internal sealed record TuningSettingsRow(
    bool UdpSocketPool,
    long ClientTimeoutMs,
    long TcpSendTimeoutMs,
    long TcpReceiveTimeoutMs,
    long QuicIdleTimeoutMs,
    long QuicMaxInboundStreams,
    long ListenBacklog,
    long UdpSendBufferKb,
    long UdpReceiveBufferKb,
    long MaxConcurrentResolutionsPerCore,
    bool ClientSubnet,
    long ClientSubnetIpv4PrefixLength,
    long ClientSubnetIpv6PrefixLength,
    IPAddress? ClientSubnetIpv4OverrideAddress,
    long? ClientSubnetIpv4OverridePrefixLength,
    IPAddress? ClientSubnetIpv6OverrideAddress,
    long? ClientSubnetIpv6OverridePrefixLength
);

/// <param name="Type">A <see cref="Dns.DnsServerBlockingType"/>.</param>
internal sealed record BlockingSettingsRow(bool Enabled, bool AllowTxtReport, long Type, long AnswerTtl);

/// <param name="ProxyType">A <see cref="TechnitiumLibrary.Net.Proxy.NetProxyType"/>.</param>
internal sealed record ForwardingSettingsRow(
    bool Concurrent,
    long Retries,
    long TimeoutMs,
    long Concurrency,
    long ProxyType,
    string? ProxyAddress,
    long? ProxyPort,
    string? ProxyUsername,
    string? ProxyPassword,
    bool ResolveFromRoot
);

internal sealed record QueryLoggingSettingsRow(
    bool LogResolverErrors,
    bool LogQueries,
    bool InMemoryStats,
    long MaxStatFileDays
);

/// <param name="LoggingType">A <see cref="DnsServerCore.LoggingType"/>.</param>
internal sealed record ServerLogSettingsRow(
    long LoggingType,
    string Folder,
    bool NoStackTrace,
    long MaxLogFileDays,
    bool UseLocalTime
);

internal sealed record ConsoleSettingsRow(
    long HttpPort,
    long HttpsPort,
    bool HttpUnixSocketEnabled,
    string? HttpUnixSocket,
    bool HttpsUnixSocketEnabled,
    string? HttpsUnixSocket,
    bool Https,
    bool Http3,
    bool RedirectHttp,
    bool SelfSigned,
    string? CertificatePath,
    string? CertificatePassword,
    string RealIpHeader,
    string FrameAncestors
);

internal sealed record EndPointRow(long Position, IPAddress Address, long Port);

internal sealed record NetworkRow(long Position, IPAddress Address, long PrefixLength);

internal sealed record AccessRow(long Position, IPAddress Address, long PrefixLength, bool Deny);

internal sealed record AddressRow(long Position, IPAddress Address);

internal sealed record PortRow(long Position, long Port);

/// <param name="Family">4 or 6.</param>
internal sealed record RateLimitRow(
    long Family,
    long Position,
    long PrefixLength,
    long UdpPerMinute,
    long TcpPerMinute
);

/// <param name="Algorithm">A <see cref="TechnitiumLibrary.Net.Dns.TsigAlgorithm"/>.</param>
internal sealed record TsigKeyRow(long Position, string Name, string Secret, long Algorithm);

/// <param name="Protocol">A <see cref="TechnitiumLibrary.Net.Dns.DnsTransportProtocol"/>.</param>
internal sealed record ForwarderRow(long Position, long Protocol, string Address);

internal sealed record ProxyBypassRow(long Position, string Value);

internal sealed record CertificateRow(string Name, byte[] Pkcs12, DateTimeOffset? SourceModifiedAt);

[CommandDatabase(DatabaseName.Porter)]
internal static partial class SettingsCommands
{
    /// <summary>The settings row, there exactly when porter.db holds settings.</summary>
    [DatabaseCommand("Sql/SelectSettings.sql")]
    public static partial IAsyncEnumerable<SettingsRow> SelectSettingsAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken
    );

    /// <summary>Deletes the settings row and, through the foreign keys, every other settings row.</summary>
    [DatabaseCommand("Sql/DeleteSettings.sql")]
    public static partial IAsyncEnumerable<NoRows> DeleteSettingsAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/InsertSettings.sql")]
    public static partial IAsyncEnumerable<NoRows> InsertSettingsAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/SelectServerSettings.sql")]
    public static partial IAsyncEnumerable<ServerSettingsRow> SelectServerSettingsAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/InsertServerSettings.sql")]
    public static partial IAsyncEnumerable<NoRows> InsertServerSettingsAsync(
        SqliteConnection connection,
        string serverDomain,
        long ipv6Mode,
        long udpPayloadSize,
        long defaultRecordTtl,
        long defaultNsRecordTtl,
        long defaultSoaRecordTtl,
        string? responsiblePerson,
        bool useSoaSerialDateScheme,
        long minSoaRefresh,
        long minSoaRetry,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/SelectListenEndPoints.sql")]
    public static partial IAsyncEnumerable<EndPointRow> SelectListenEndPointsAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/InsertListenEndPoint.sql")]
    public static partial IAsyncEnumerable<NoRows> InsertListenEndPointAsync(
        SqliteConnection connection,
        long position,
        IPAddress address,
        long port,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/SelectTransferNetworks.sql")]
    public static partial IAsyncEnumerable<NetworkRow> SelectTransferNetworksAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/InsertTransferNetwork.sql")]
    public static partial IAsyncEnumerable<NoRows> InsertTransferNetworkAsync(
        SqliteConnection connection,
        long position,
        IPAddress address,
        long prefixLength,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/SelectNotifyNetworks.sql")]
    public static partial IAsyncEnumerable<NetworkRow> SelectNotifyNetworksAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/InsertNotifyNetwork.sql")]
    public static partial IAsyncEnumerable<NoRows> InsertNotifyNetworkAsync(
        SqliteConnection connection,
        long position,
        IPAddress address,
        long prefixLength,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/SelectRecursionSettings.sql")]
    public static partial IAsyncEnumerable<RecursionSettingsRow> SelectRecursionSettingsAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/InsertRecursionSettings.sql")]
    public static partial IAsyncEnumerable<NoRows> InsertRecursionSettingsAsync(
        SqliteConnection connection,
        long mode,
        bool dnssecValidation,
        bool qnameMinimization,
        bool randomizeName,
        bool locallyServedZones,
        long retries,
        long timeoutMs,
        long concurrency,
        long maxStackCount,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/SelectRecursionAllowedFrom.sql")]
    public static partial IAsyncEnumerable<AccessRow> SelectRecursionAllowedFromAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/InsertRecursionAllowedFrom.sql")]
    public static partial IAsyncEnumerable<NoRows> InsertRecursionAllowedFromAsync(
        SqliteConnection connection,
        long position,
        IPAddress address,
        long prefixLength,
        bool deny,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/SelectCacheSettings.sql")]
    public static partial IAsyncEnumerable<CacheSettingsRow> SelectCacheSettingsAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/InsertCacheSettings.sql")]
    public static partial IAsyncEnumerable<NoRows> InsertCacheSettingsAsync(
        SqliteConnection connection,
        bool saveToDisk,
        bool serveStale,
        long serveStaleTtl,
        long serveStaleAnswerTtl,
        long serveStaleResetTtl,
        long serveStaleMaxWaitMs,
        long maximumEntries,
        long minimumRecordTtl,
        long maximumRecordTtl,
        long negativeRecordTtl,
        long failureRecordTtl,
        bool prefetch,
        long prefetchEligibility,
        long prefetchTrigger,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/SelectEncryptedDnsSettings.sql")]
    public static partial IAsyncEnumerable<EncryptedDnsSettingsRow> SelectEncryptedDnsSettingsAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/InsertEncryptedDnsSettings.sql")]
    public static partial IAsyncEnumerable<NoRows> InsertEncryptedDnsSettingsAsync(
        SqliteConnection connection,
        bool dot,
        long dotPort,
        bool doh,
        long dohPort,
        bool doh3,
        bool doq,
        long doqPort,
        bool plainHttpDoh,
        long plainHttpDohPort,
        bool plainHttpDohUnixSocketEnabled,
        string? plainHttpDohUnixSocket,
        bool dohUnixSocketEnabled,
        string? dohUnixSocket,
        bool dohHelpRedirect,
        bool proxyProtocolUdp,
        long proxyProtocolUdpPort,
        bool proxyProtocolTcp,
        long proxyProtocolTcpPort,
        bool clientSubnetFromProxies,
        string? certificatePath,
        string? certificatePassword,
        string realIpHeader,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/SelectDnsTrustedProxies.sql")]
    public static partial IAsyncEnumerable<AccessRow> SelectDnsTrustedProxiesAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/InsertDnsTrustedProxy.sql")]
    public static partial IAsyncEnumerable<NoRows> InsertDnsTrustedProxyAsync(
        SqliteConnection connection,
        long position,
        IPAddress address,
        long prefixLength,
        bool deny,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/SelectRateLimitingSettings.sql")]
    public static partial IAsyncEnumerable<RateLimitingSettingsRow> SelectRateLimitingSettingsAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/InsertRateLimitingSettings.sql")]
    public static partial IAsyncEnumerable<NoRows> InsertRateLimitingSettingsAsync(
        SqliteConnection connection,
        long sampleMinutes,
        long udpTruncationPercent,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/SelectRateLimits.sql")]
    public static partial IAsyncEnumerable<RateLimitRow> SelectRateLimitsAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/InsertRateLimit.sql")]
    public static partial IAsyncEnumerable<NoRows> InsertRateLimitAsync(
        SqliteConnection connection,
        long family,
        long position,
        long prefixLength,
        long udpPerMinute,
        long tcpPerMinute,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/SelectRateLimitBypassNetworks.sql")]
    public static partial IAsyncEnumerable<NetworkRow> SelectRateLimitBypassNetworksAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/InsertRateLimitBypassNetwork.sql")]
    public static partial IAsyncEnumerable<NoRows> InsertRateLimitBypassNetworkAsync(
        SqliteConnection connection,
        long position,
        IPAddress address,
        long prefixLength,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/SelectTsigKeys.sql")]
    public static partial IAsyncEnumerable<TsigKeyRow> SelectTsigKeysAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/InsertTsigKey.sql")]
    public static partial IAsyncEnumerable<NoRows> InsertTsigKeyAsync(
        SqliteConnection connection,
        long position,
        string name,
        string secret,
        long algorithm,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/SelectTuningSettings.sql")]
    public static partial IAsyncEnumerable<TuningSettingsRow> SelectTuningSettingsAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/InsertTuningSettings.sql")]
    public static partial IAsyncEnumerable<NoRows> InsertTuningSettingsAsync(
        SqliteConnection connection,
        bool udpSocketPool,
        long clientTimeoutMs,
        long tcpSendTimeoutMs,
        long tcpReceiveTimeoutMs,
        long quicIdleTimeoutMs,
        long quicMaxInboundStreams,
        long listenBacklog,
        long udpSendBufferKb,
        long udpReceiveBufferKb,
        long maxConcurrentResolutionsPerCore,
        bool clientSubnet,
        long clientSubnetIpv4PrefixLength,
        long clientSubnetIpv6PrefixLength,
        IPAddress? clientSubnetIpv4OverrideAddress,
        long? clientSubnetIpv4OverridePrefixLength,
        IPAddress? clientSubnetIpv6OverrideAddress,
        long? clientSubnetIpv6OverridePrefixLength,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/SelectIpv4SourceNetworks.sql")]
    public static partial IAsyncEnumerable<NetworkRow> SelectIpv4SourceNetworksAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/InsertIpv4SourceNetwork.sql")]
    public static partial IAsyncEnumerable<NoRows> InsertIpv4SourceNetworkAsync(
        SqliteConnection connection,
        long position,
        IPAddress address,
        long prefixLength,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/SelectIpv6SourceNetworks.sql")]
    public static partial IAsyncEnumerable<NetworkRow> SelectIpv6SourceNetworksAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/InsertIpv6SourceNetwork.sql")]
    public static partial IAsyncEnumerable<NoRows> InsertIpv6SourceNetworkAsync(
        SqliteConnection connection,
        long position,
        IPAddress address,
        long prefixLength,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/SelectUdpExcludedPorts.sql")]
    public static partial IAsyncEnumerable<PortRow> SelectUdpExcludedPortsAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/InsertUdpExcludedPort.sql")]
    public static partial IAsyncEnumerable<NoRows> InsertUdpExcludedPortAsync(
        SqliteConnection connection,
        long position,
        long port,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/SelectBlockingSettings.sql")]
    public static partial IAsyncEnumerable<BlockingSettingsRow> SelectBlockingSettingsAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/InsertBlockingSettings.sql")]
    public static partial IAsyncEnumerable<NoRows> InsertBlockingSettingsAsync(
        SqliteConnection connection,
        bool enabled,
        bool allowTxtReport,
        long type,
        long answerTtl,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/SelectBlockingBypassNetworks.sql")]
    public static partial IAsyncEnumerable<NetworkRow> SelectBlockingBypassNetworksAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/InsertBlockingBypassNetwork.sql")]
    public static partial IAsyncEnumerable<NoRows> InsertBlockingBypassNetworkAsync(
        SqliteConnection connection,
        long position,
        IPAddress address,
        long prefixLength,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/SelectBlockingCustomAddresses.sql")]
    public static partial IAsyncEnumerable<AddressRow> SelectBlockingCustomAddressesAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/InsertBlockingCustomAddress.sql")]
    public static partial IAsyncEnumerable<NoRows> InsertBlockingCustomAddressAsync(
        SqliteConnection connection,
        long position,
        IPAddress address,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/SelectForwardingSettings.sql")]
    public static partial IAsyncEnumerable<ForwardingSettingsRow> SelectForwardingSettingsAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/InsertForwardingSettings.sql")]
    public static partial IAsyncEnumerable<NoRows> InsertForwardingSettingsAsync(
        SqliteConnection connection,
        bool concurrent,
        long retries,
        long timeoutMs,
        long concurrency,
        long proxyType,
        string? proxyAddress,
        long? proxyPort,
        string? proxyUsername,
        string? proxyPassword,
        bool resolveFromRoot,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/SelectForwarders.sql")]
    public static partial IAsyncEnumerable<ForwarderRow> SelectForwardersAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/InsertForwarder.sql")]
    public static partial IAsyncEnumerable<NoRows> InsertForwarderAsync(
        SqliteConnection connection,
        long position,
        long protocol,
        string address,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/SelectProxyBypass.sql")]
    public static partial IAsyncEnumerable<ProxyBypassRow> SelectProxyBypassAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/InsertProxyBypass.sql")]
    public static partial IAsyncEnumerable<NoRows> InsertProxyBypassAsync(
        SqliteConnection connection,
        long position,
        string value,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/SelectQueryLoggingSettings.sql")]
    public static partial IAsyncEnumerable<QueryLoggingSettingsRow> SelectQueryLoggingSettingsAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/InsertQueryLoggingSettings.sql")]
    public static partial IAsyncEnumerable<NoRows> InsertQueryLoggingSettingsAsync(
        SqliteConnection connection,
        bool logResolverErrors,
        bool logQueries,
        bool inMemoryStats,
        long maxStatFileDays,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/SelectServerLogSettings.sql")]
    public static partial IAsyncEnumerable<ServerLogSettingsRow> SelectServerLogSettingsAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/InsertServerLogSettings.sql")]
    public static partial IAsyncEnumerable<NoRows> InsertServerLogSettingsAsync(
        SqliteConnection connection,
        long loggingType,
        string folder,
        bool noStackTrace,
        long maxLogFileDays,
        bool useLocalTime,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/SelectConsoleSettings.sql")]
    public static partial IAsyncEnumerable<ConsoleSettingsRow> SelectConsoleSettingsAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/InsertConsoleSettings.sql")]
    public static partial IAsyncEnumerable<NoRows> InsertConsoleSettingsAsync(
        SqliteConnection connection,
        long httpPort,
        long httpsPort,
        bool httpUnixSocketEnabled,
        string? httpUnixSocket,
        bool httpsUnixSocketEnabled,
        string? httpsUnixSocket,
        bool https,
        bool http3,
        bool redirectHttp,
        bool selfSigned,
        string? certificatePath,
        string? certificatePassword,
        string realIpHeader,
        string frameAncestors,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/SelectConsoleListenAddresses.sql")]
    public static partial IAsyncEnumerable<AddressRow> SelectConsoleListenAddressesAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/InsertConsoleListenAddress.sql")]
    public static partial IAsyncEnumerable<NoRows> InsertConsoleListenAddressAsync(
        SqliteConnection connection,
        long position,
        IPAddress address,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/SelectConsoleTrustedProxies.sql")]
    public static partial IAsyncEnumerable<AccessRow> SelectConsoleTrustedProxiesAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/InsertConsoleTrustedProxy.sql")]
    public static partial IAsyncEnumerable<NoRows> InsertConsoleTrustedProxyAsync(
        SqliteConnection connection,
        long position,
        IPAddress address,
        long prefixLength,
        bool deny,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/SelectCertificates.sql")]
    public static partial IAsyncEnumerable<CertificateRow> SelectCertificatesAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken
    );

    [DatabaseCommand("Sql/InsertCertificate.sql")]
    public static partial IAsyncEnumerable<NoRows> InsertCertificateAsync(
        SqliteConnection connection,
        string name,
        byte[] pkcs12,
        DateTimeOffset? sourceModifiedAt,
        CancellationToken cancellationToken
    );
}
