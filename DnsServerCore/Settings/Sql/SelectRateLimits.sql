SELECT
    family
    , position
    , prefix_length
    , udp_per_minute
    , tcp_per_minute
FROM settings_rate_limits
ORDER BY family, position
