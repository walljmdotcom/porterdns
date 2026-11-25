#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Mail;
using System.Net.Sockets;
using DnsServerCore.Settings;
using TechnitiumLibrary.Net;
using TechnitiumLibrary.Net.Dns;
using TechnitiumLibrary.Net.Dns.ClientConnection;
using TechnitiumLibrary.Net.Dns.ResourceRecords;
using TechnitiumLibrary.Net.Proxy;

namespace DnsServerCore.Dns;

/// <summary>How the settings upstream kept in dns.config reach porter.db, and come back from it.</summary>
public sealed partial class DnsServer
{
    const string DnsTlsCertificateName = "DNS Server TLS certificate";

    /// <summary>Called when a renewed certificate file replaced the stored certificate, so porter.db gets it.</summary>
    internal Action? CertificateChanged { get; set; }

    /// <summary>The certificate porter.db keeps for the certificate path, as read from its file.</summary>
    internal StoredCertificate? StoredTlsCertificate => _dnsTlsCertificate;

    /// <summary>
    /// Takes a first start's settings: upstream's dns.config when there is one, or the defaults and the DNS_SERVER_*
    /// variables when <paramref name="dnsConfig"/> is null.
    /// </summary>
    internal void ImportConfig(Stream? dnsConfig)
    {
        if (dnsConfig is null)
        {
            ApplyDefaultSettings();
            TookDefaultSettings = true;
        }
        else
        {
            ReadConfig(dnsConfig);
        }
    }

    /// <summary>
    /// True when this start made a new server: porter.db held no settings and there was no upstream dns.config to
    /// import. The one-time imports of other features use it to pick a new server's defaults.
    /// </summary>
    internal bool TookDefaultSettings { get; private set; }

    /// <summary>Every setting dns.config held, and the certificate the encrypted DNS listeners present.</summary>
    internal StoredDnsSettings CaptureSettings()
    {
        List<AddressRow> customBlockingAddresses = [];
        foreach (DnsARecordData record in _customBlockingARecords)
            customBlockingAddresses.Add(new AddressRow(customBlockingAddresses.Count, record.Address));

        foreach (DnsAAAARecordData record in _customBlockingAAAARecords)
            customBlockingAddresses.Add(new AddressRow(customBlockingAddresses.Count, record.Address));

        NetProxy? proxy = _proxy;
        NetworkCredential? credential = proxy?.Credential;

        return new StoredDnsSettings(
            new ServerSettingsRow(
                _serverDomain,
                (long)_ipv6Mode,
                _udpPayloadSize,
                _authZoneManager.DefaultRecordTtl,
                _authZoneManager.DefaultNsRecordTtl,
                _authZoneManager.DefaultSoaRecordTtl,
                _defaultResponsiblePerson?.Address,
                _authZoneManager.UseSoaSerialDateScheme,
                _authZoneManager.MinSoaRefresh,
                _authZoneManager.MinSoaRetry
            ),
            [.. _localEndPoints.Select(static (endPoint, i) => new EndPointRow(i, endPoint.Address, endPoint.Port))],
            StoredSettings.Networks(_zoneTransferAllowedNetworks),
            StoredSettings.Networks(_notifyAllowedNetworks),
            new RecursionSettingsRow(
                (long)_recursion,
                _dnssecValidation,
                _qnameMinimization,
                _randomizeName,
                _locallyServedDnsZones,
                _resolverRetries,
                _resolverTimeout,
                _resolverConcurrency,
                _resolverMaxStackCount
            ),
            StoredSettings.AccessList(_recursionNetworkACL),
            new CacheSettingsRow(
                _saveCacheToDisk,
                _serveStale,
                _cacheZoneManager.ServeStaleTtl,
                _cacheZoneManager.ServeStaleAnswerTtl,
                _cacheZoneManager.ServeStaleResetTtl,
                _serveStaleMaxWaitTime,
                _cacheZoneManager.MaximumEntries,
                _cacheZoneManager.MinimumRecordTtl,
                _cacheZoneManager.MaximumRecordTtl,
                _cacheZoneManager.NegativeRecordTtl,
                _cacheZoneManager.FailureRecordTtl,
                _enableCachePrefetch,
                _cachePrefetchEligibility,
                _cachePrefetchTrigger
            ),
            new EncryptedDnsSettingsRow(
                _enableDnsOverTls,
                _dnsOverTlsPort,
                _enableDnsOverHttps,
                _dnsOverHttpsPort,
                _enableDnsOverHttp3,
                _enableDnsOverQuic,
                _dnsOverQuicPort,
                _enableDnsOverHttp,
                _dnsOverHttpPort,
                _enableDnsOverHttpUnixSocket,
                _dnsOverHttpUnixSocket,
                _enableDnsOverHttpsUnixSocket,
                _dnsOverHttpsUnixSocket,
                _enableDnsOverHttpHelpRedirect,
                _enableDnsOverUdpProxy,
                _dnsOverUdpProxyPort,
                _enableDnsOverTcpProxy,
                _dnsOverTcpProxyPort,
                _enableEDnsClientSubnetSourceAddress,
                _dnsTlsCertificatePath,
                _dnsTlsCertificatePassword,
                _dnsOverHttpRealIpHeader
            ),
            StoredSettings.AccessList(_dnsReverseProxyNetworkACL),
            new RateLimitingSettingsRow(_qpmLimitSampleMinutes, _qpmLimitUdpTruncationPercentage),
            [.. RateLimits(4, _qpmPrefixLimitsIPv4), .. RateLimits(6, _qpmPrefixLimitsIPv6)],
            StoredSettings.Networks(_qpmLimitBypassList),
            [
                .. (_tsigKeys ?? new Dictionary<string, TsigKey>()).Values.Select(
                    static (key, i) => new TsigKeyRow(i, key.KeyName, key.SharedSecret, (long)key.Algorithm)
                ),
            ],
            new TuningSettingsRow(
                _enableUdpSocketPool,
                _clientTimeout,
                _tcpSendTimeout,
                _tcpReceiveTimeout,
                _quicIdleTimeout,
                _quicMaxInboundStreams,
                _listenBacklog,
                _udpSendBufferSizeKB,
                _udpReceiveBufferSizeKB,
                _maxConcurrentResolutionsPerCore,
                _eDnsClientSubnet,
                _eDnsClientSubnetIPv4PrefixLength,
                _eDnsClientSubnetIPv6PrefixLength,
                _eDnsClientSubnetIpv4Override?.Address,
                _eDnsClientSubnetIpv4Override?.PrefixLength,
                _eDnsClientSubnetIpv6Override?.Address,
                _eDnsClientSubnetIpv6Override?.PrefixLength
            ),
            StoredSettings.Networks(DnsClientConnection.IPv4SourceAddresses),
            StoredSettings.Networks(DnsClientConnection.IPv6SourceAddresses),
            [.. (UdpClientConnection.SocketPoolExcludedPorts ?? []).Select(static (port, i) => new PortRow(i, port))],
            new BlockingSettingsRow(_enableBlocking, _allowTxtBlockingReport, (long)_blockingType, _blockingAnswerTtl),
            StoredSettings.Networks(_blockingBypassList),
            customBlockingAddresses,
            new ForwardingSettingsRow(
                _concurrentForwarding,
                _forwarderRetries,
                _forwarderTimeout,
                _forwarderConcurrency,
                (long)(proxy?.Type ?? NetProxyType.None),
                proxy?.Address,
                proxy?.Port,
                credential?.UserName,
                credential?.Password,
                _resolveFromRoot
            ),
            [
                .. ConfiguredForwarders.Select(
                    static (forwarder, i) => new ForwarderRow(i, (long)forwarder.Protocol, forwarder.OriginalAddress)
                ),
            ],
            [.. (proxy?.BypassList ?? []).Select(static (item, i) => new ProxyBypassRow(i, item.Value))],
            new QueryLoggingSettingsRow(
                _resolverLog is not null,
                _queryLog is not null,
                _statsManager.EnableInMemoryStats,
                _statsManager.MaxStatFileDays
            ),
            _dnsTlsCertificate
        );
    }

    /// <summary>
    /// Replaces the settings with what porter.db holds, as reading dns.config would, and loads the stored
    /// certificate.
    /// </summary>
    /// <exception cref="InvalidDataException">A value is one the server can't take.</exception>
    internal void LoadSettings(StoredDnsSettings settings)
    {
        ServerSettingsRow server = settings.Server;
        try
        {
            ServerDomain = server.ServerDomain;
        }
        catch
        {
            // As dns.config's reader does, a name that fails the check is kept as it is.
            _serverDomain = server.ServerDomain;
        }

        _localEndPoints = settings.ListenEndPoints.Count > 0
            ? [.. settings.ListenEndPoints.Select(static row => new IPEndPoint(row.Address, checked((ushort)row.Port)))]
            : [new IPEndPoint(IPAddress.Any, 53), new IPEndPoint(IPAddress.IPv6Any, 53)];

        DnsClientConnection.IPv4SourceAddresses = StoredSettings.Networks(settings.Ipv4SourceNetworks);
        DnsClientConnection.IPv6SourceAddresses = StoredSettings.Networks(settings.Ipv6SourceNetworks);

        _authZoneManager.DefaultRecordTtl = checked((uint)server.DefaultRecordTtl);
        _authZoneManager.DefaultNsRecordTtl = checked((uint)server.DefaultNsRecordTtl);
        _authZoneManager.DefaultSoaRecordTtl = checked((uint)server.DefaultSoaRecordTtl);
        _defaultResponsiblePerson = server.ResponsiblePerson is string rp ? new MailAddress(rp) : null;
        _authZoneManager.UseSoaSerialDateScheme = server.UseSoaSerialDateScheme;
        _authZoneManager.MinSoaRefresh = checked((uint)server.MinSoaRefresh);
        _authZoneManager.MinSoaRetry = checked((uint)server.MinSoaRetry);

        _zoneTransferAllowedNetworks = StoredSettings.Networks(settings.TransferNetworks);
        _notifyAllowedNetworks = StoredSettings.Networks(settings.NotifyNetworks);

        _ipv6Mode = StoredSettings.Enum<IPv6Mode>(server.Ipv6Mode, "IPv6 mode");

        TuningSettingsRow tuning = settings.Tuning;
        _enableUdpSocketPool = tuning.UdpSocketPool;
        UdpClientConnection.SocketPoolExcludedPorts =
            [.. settings.UdpExcludedPorts.Select(static row => checked((ushort)row.Port))];

        _udpPayloadSize = checked((ushort)server.UdpPayloadSize);

        RecursionSettingsRow recursion = settings.Recursion;
        _dnssecValidation = recursion.DnssecValidation;

        _eDnsClientSubnet = tuning.ClientSubnet;
        _eDnsClientSubnetIPv4PrefixLength = checked((byte)tuning.ClientSubnetIpv4PrefixLength);
        _eDnsClientSubnetIPv6PrefixLength = checked((byte)tuning.ClientSubnetIpv6PrefixLength);
        _eDnsClientSubnetIpv4Override = StoredSettings.Network(
            tuning.ClientSubnetIpv4OverrideAddress,
            tuning.ClientSubnetIpv4OverridePrefixLength
        );
        _eDnsClientSubnetIpv6Override = StoredSettings.Network(
            tuning.ClientSubnetIpv6OverrideAddress,
            tuning.ClientSubnetIpv6OverridePrefixLength
        );

        Dictionary<int, (int, int)> qpmPrefixLimitsIPv4 = [];
        Dictionary<int, (int, int)> qpmPrefixLimitsIPv6 = [];
        foreach (RateLimitRow row in settings.RateLimits)
        {
            Dictionary<int, (int, int)> limits = row.Family == 4 ? qpmPrefixLimitsIPv4 : qpmPrefixLimitsIPv6;
            (int, int) perMinute = (checked((int)row.UdpPerMinute), checked((int)row.TcpPerMinute));
            limits.Add(checked((int)row.PrefixLength), perMinute);
        }

        _qpmPrefixLimitsIPv4 = qpmPrefixLimitsIPv4;
        _qpmPrefixLimitsIPv6 = qpmPrefixLimitsIPv6;

        _qpmLimitSampleMinutes = checked((int)settings.RateLimiting.SampleMinutes);
        _qpmLimitUdpTruncationPercentage = checked((int)settings.RateLimiting.UdpTruncationPercent);
        _qpmLimitBypassList = StoredSettings.Networks(settings.RateLimitBypassNetworks);

        _clientTimeout = checked((int)tuning.ClientTimeoutMs);
        _tcpSendTimeout = checked((int)tuning.TcpSendTimeoutMs);
        _tcpReceiveTimeout = checked((int)tuning.TcpReceiveTimeoutMs);
        _quicIdleTimeout = checked((int)tuning.QuicIdleTimeoutMs);
        _quicMaxInboundStreams = checked((int)tuning.QuicMaxInboundStreams);
        _listenBacklog = checked((int)tuning.ListenBacklog);
        _udpSendBufferSizeKB = checked((int)tuning.UdpSendBufferKb);
        _udpReceiveBufferSizeKB = checked((int)tuning.UdpReceiveBufferKb);
        MaxConcurrentResolutionsPerCore = checked((ushort)tuning.MaxConcurrentResolutionsPerCore);

        EncryptedDnsSettingsRow encrypted = settings.EncryptedDns;
        _enableEDnsClientSubnetSourceAddress = encrypted.ClientSubnetFromProxies;
        _enableDnsOverUdpProxy = encrypted.ProxyProtocolUdp;
        _enableDnsOverTcpProxy = encrypted.ProxyProtocolTcp;
        _enableDnsOverHttp = encrypted.PlainHttpDoh;
        _enableDnsOverHttpUnixSocket = encrypted.PlainHttpDohUnixSocketEnabled;
        _enableDnsOverHttpsUnixSocket = encrypted.DohUnixSocketEnabled;
        _enableDnsOverTls = encrypted.Dot;
        _enableDnsOverHttps = encrypted.Doh;
        _enableDnsOverHttp3 = encrypted.Doh3;
        _enableDnsOverQuic = encrypted.Doq;
        _enableDnsOverHttpHelpRedirect = encrypted.DohHelpRedirect;
        _dnsOverUdpProxyPort = checked((int)encrypted.ProxyProtocolUdpPort);
        _dnsOverTcpProxyPort = checked((int)encrypted.ProxyProtocolTcpPort);
        _dnsOverHttpPort = checked((int)encrypted.PlainHttpDohPort);
        _dnsOverHttpUnixSocket = encrypted.PlainHttpDohUnixSocket;
        _dnsOverHttpsUnixSocket = encrypted.DohUnixSocket;
        _dnsOverTlsPort = checked((int)encrypted.DotPort);
        _dnsOverHttpsPort = checked((int)encrypted.DohPort);
        _dnsOverQuicPort = checked((int)encrypted.DoqPort);
        _dnsReverseProxyNetworkACL = StoredSettings.AccessList(settings.DnsTrustedProxies);
        _dnsTlsCertificatePath = encrypted.CertificatePath;
        _dnsTlsCertificatePassword = encrypted.CertificatePassword;
        _dnsOverHttpRealIpHeader = encrypted.RealIpHeader;

        Dictionary<string, TsigKey> tsigKeys = new(settings.TsigKeys.Count);
        foreach (TsigKeyRow row in settings.TsigKeys)
        {
            TsigAlgorithm algorithm = StoredSettings.Enum<TsigAlgorithm>(row.Algorithm, "TSIG algorithm");
            tsigKeys.Add(row.Name, new TsigKey(row.Name, row.Secret, algorithm));
        }

        _tsigKeys = tsigKeys;

        _recursion = StoredSettings.Enum<DnsServerRecursion>(recursion.Mode, "recursion setting");
        _recursionNetworkACL = StoredSettings.AccessList(settings.RecursionAllowedFrom);
        _randomizeName = recursion.RandomizeName;
        _qnameMinimization = recursion.QnameMinimization;
        _locallyServedDnsZones = recursion.LocallyServedZones;
        _resolverRetries = checked((int)recursion.Retries);
        _resolverTimeout = checked((int)recursion.TimeoutMs);
        _resolverConcurrency = checked((int)recursion.Concurrency);
        _resolverMaxStackCount = checked((int)recursion.MaxStackCount);

        CacheSettingsRow cache = settings.Cache;
        _saveCacheToDisk = cache.SaveToDisk;
        _serveStale = cache.ServeStale;
        _cacheZoneManager.ServeStaleTtl = checked((uint)cache.ServeStaleTtl);
        _cacheZoneManager.ServeStaleAnswerTtl = checked((uint)cache.ServeStaleAnswerTtl);
        _cacheZoneManager.ServeStaleResetTtl = checked((uint)cache.ServeStaleResetTtl);
        _serveStaleMaxWaitTime = checked((int)cache.ServeStaleMaxWaitMs);
        _cacheZoneManager.MaximumEntries = cache.MaximumEntries;
        _cacheZoneManager.MinimumRecordTtl = checked((uint)cache.MinimumRecordTtl);
        _cacheZoneManager.MaximumRecordTtl = checked((uint)cache.MaximumRecordTtl);
        _cacheZoneManager.NegativeRecordTtl = checked((uint)cache.NegativeRecordTtl);
        _cacheZoneManager.FailureRecordTtl = checked((uint)cache.FailureRecordTtl);
        _enableCachePrefetch = cache.Prefetch;
        _cachePrefetchEligibility = checked((int)cache.PrefetchEligibility);
        _cachePrefetchTrigger = checked((int)cache.PrefetchTrigger);

        BlockingSettingsRow blocking = settings.Blocking;
        _enableBlocking = blocking.Enabled;
        _allowTxtBlockingReport = blocking.AllowTxtReport;
        _blockingBypassList = StoredSettings.Networks(settings.BlockingBypassNetworks);
        _blockingType = StoredSettings.Enum<DnsServerBlockingType>(blocking.Type, "blocking type");

        List<DnsARecordData> aRecords = [];
        List<DnsAAAARecordData> aaaaRecords = [];
        foreach (AddressRow row in settings.BlockingCustomAddresses)
        {
            switch (row.Address.AddressFamily)
            {
                case AddressFamily.InterNetwork:
                    aRecords.Add(new DnsARecordData(row.Address));
                    break;

                case AddressFamily.InterNetworkV6:
                    aaaaRecords.Add(new DnsAAAARecordData(row.Address));
                    break;
            }
        }

        _customBlockingARecords = aRecords;
        _customBlockingAAAARecords = aaaaRecords;
        _blockingAnswerTtl = checked((uint)blocking.AnswerTtl);

        ForwardingSettingsRow forwarding = settings.Forwarding;
        _proxy = StoredProxy(forwarding, settings.ProxyBypass);

        SetForwarders(
            [
                .. settings.Forwarders.Select(static row => NameServerAddress.Parse(
                    row.Address,
                    StoredSettings.Enum<DnsTransportProtocol>(row.Protocol, "forwarder protocol")
                )),
            ],
            forwarding.ResolveFromRoot
        );

        _concurrentForwarding = forwarding.Concurrent;
        _forwarderRetries = checked((int)forwarding.Retries);
        _forwarderTimeout = checked((int)forwarding.TimeoutMs);
        _forwarderConcurrency = checked((int)forwarding.Concurrency);

        QueryLoggingSettingsRow logging = settings.QueryLogging;
        _resolverLog = logging.LogResolverErrors ? _log : null;
        _queryLog = logging.LogQueries ? _log : null;
        _statsManager.EnableInMemoryStats = logging.InMemoryStats;
        _statsManager.MaxStatFileDays = checked((int)logging.MaxStatFileDays);

        _dnsTlsCertificate = settings.Certificate;
        LoadStoredDnsTlsCertificate("porter.db, as read from " + _dnsTlsCertificatePath);
    }

    private static IEnumerable<RateLimitRow> RateLimits(long family, Dictionary<int, (int, int)> limits) =>
        limits.Select(
            (limit, i) => new RateLimitRow(family, i, limit.Key, limit.Value.Item1, limit.Value.Item2)
        );

    private static NetProxy? StoredProxy(ForwardingSettingsRow forwarding, List<ProxyBypassRow> bypass)
    {
        NetProxyType type = StoredSettings.Enum<NetProxyType>(forwarding.ProxyType, "proxy type");
        if (type == NetProxyType.None)
            return null;

        if ((forwarding.ProxyAddress is not string address) || (forwarding.ProxyPort is not long port))
            throw new InvalidDataException("a proxy is set with no address or port");

        NetworkCredential? credential = (forwarding.ProxyUsername is string username)
            ? new NetworkCredential(username, forwarding.ProxyPassword)
            : null;

        NetProxy proxy = NetProxy.CreateProxy(type, address, checked((int)port), credential);
        proxy.BypassList = [.. bypass.Select(static row => new NetProxyBypassItem(row.Value))];
        return proxy;
    }
}
