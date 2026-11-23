SELECT
    http_port
    , https_port
    , http_unix_socket_enabled
    , http_unix_socket
    , https_unix_socket_enabled
    , https_unix_socket
    , https
    , http3
    , redirect_http
    , self_signed
    , certificate_path
    , certificate_password
    , real_ip_header
    , frame_ancestors
FROM settings_console
