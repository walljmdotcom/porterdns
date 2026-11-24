SELECT
    position
    , address
    , prefix_length
    , deny
FROM settings_ui_trusted_proxies
ORDER BY position
