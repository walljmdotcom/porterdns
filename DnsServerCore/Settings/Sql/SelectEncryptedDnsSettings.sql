SELECT
    dot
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
FROM settings_encrypted_dns
