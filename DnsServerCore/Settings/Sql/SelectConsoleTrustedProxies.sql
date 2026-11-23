SELECT
    position
    , address
    , prefix_length
    , deny
FROM settings_console_trusted_proxies
ORDER BY position
