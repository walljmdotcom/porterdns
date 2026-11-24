INSERT INTO settings_forwarding (
    id
    , concurrent
    , retries
    , timeout_ms
    , concurrency
    , proxy_type
    , proxy_address
    , proxy_port
    , proxy_username
    , proxy_password
    , resolve_from_root
)
VALUES (
    1
    , $concurrent
    , $retries
    , $timeoutMs
    , $concurrency
    , $proxyType
    , $proxyAddress
    , $proxyPort
    , $proxyUsername
    , $proxyPassword
    , $resolveFromRoot
)
