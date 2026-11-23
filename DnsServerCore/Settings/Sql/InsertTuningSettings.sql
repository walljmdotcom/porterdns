INSERT INTO settings_tuning (
    id
    , udp_socket_pool
    , client_timeout_ms
    , tcp_send_timeout_ms
    , tcp_receive_timeout_ms
    , quic_idle_timeout_ms
    , quic_max_inbound_streams
    , listen_backlog
    , udp_send_buffer_kb
    , udp_receive_buffer_kb
    , max_concurrent_resolutions_per_core
    , client_subnet
    , client_subnet_ipv4_prefix_length
    , client_subnet_ipv6_prefix_length
    , client_subnet_ipv4_override_address
    , client_subnet_ipv4_override_prefix_length
    , client_subnet_ipv6_override_address
    , client_subnet_ipv6_override_prefix_length
)
VALUES (
    1
    , $udpSocketPool
    , $clientTimeoutMs
    , $tcpSendTimeoutMs
    , $tcpReceiveTimeoutMs
    , $quicIdleTimeoutMs
    , $quicMaxInboundStreams
    , $listenBacklog
    , $udpSendBufferKb
    , $udpReceiveBufferKb
    , $maxConcurrentResolutionsPerCore
    , $clientSubnet
    , $clientSubnetIpv4PrefixLength
    , $clientSubnetIpv6PrefixLength
    , $clientSubnetIpv4OverrideAddress
    , $clientSubnetIpv4OverridePrefixLength
    , $clientSubnetIpv6OverrideAddress
    , $clientSubnetIpv6OverridePrefixLength
)
