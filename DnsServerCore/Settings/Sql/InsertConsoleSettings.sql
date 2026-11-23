INSERT INTO settings_console (
    id
    , http_port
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
)
VALUES (
    1
    , $httpPort
    , $httpsPort
    , $httpUnixSocketEnabled
    , $httpUnixSocket
    , $httpsUnixSocketEnabled
    , $httpsUnixSocket
    , $https
    , $http3
    , $redirectHttp
    , $selfSigned
    , $certificatePath
    , $certificatePassword
    , $realIpHeader
    , $frameAncestors
)
