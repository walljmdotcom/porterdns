SELECT
    position
    , address
    , prefix_length
    , deny
FROM settings_encrypted_dns_trusted_proxies
ORDER BY position
