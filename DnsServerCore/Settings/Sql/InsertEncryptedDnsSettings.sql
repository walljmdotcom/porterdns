INSERT INTO settings_encrypted_dns (
    id
    , dot
    , dot_port
    , doh
    , doh_port
    , doh3
    , doq
    , doq_port
    , plain_http_doh
    , plain_http_doh_port
    , plain_http_doh_unix_socket_enabled
    , plain_http_doh_unix_socket
    , doh_unix_socket_enabled
    , doh_unix_socket
    , doh_help_redirect
    , proxy_protocol_udp
    , proxy_protocol_udp_port
    , proxy_protocol_tcp
    , proxy_protocol_tcp_port
    , client_subnet_from_proxies
    , certificate_path
    , certificate_password
    , real_ip_header
)
VALUES (
    1
    , $dot
    , $dotPort
    , $doh
    , $dohPort
    , $doh3
    , $doq
    , $doqPort
    , $plainHttpDoh
    , $plainHttpDohPort
    , $plainHttpDohUnixSocketEnabled
    , $plainHttpDohUnixSocket
    , $dohUnixSocketEnabled
    , $dohUnixSocket
    , $dohHelpRedirect
    , $proxyProtocolUdp
    , $proxyProtocolUdpPort
    , $proxyProtocolTcp
    , $proxyProtocolTcpPort
    , $clientSubnetFromProxies
    , $certificatePath
    , $certificatePassword
    , $realIpHeader
)
