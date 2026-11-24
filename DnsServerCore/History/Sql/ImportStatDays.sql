INSERT INTO stat_buckets (
    start, device_id, local, cached, resolved, blocked, dropped, no_error, nx_domain, server_failure, refused
)
SELECT
    day.starts_at
    , ''
    , day.authoritative
    , day.cached
    , day.recursive
    , day.blocked
    , day.dropped
    , day.no_error
    , day.nx_domain
    , day.server_failure
    , day.refused
FROM stat_periods AS day
WHERE day.span_minutes = 1440
    AND NOT EXISTS (
        SELECT 1
        FROM stat_periods AS minute
        WHERE minute.span_minutes = 1
            AND minute.starts_at >= day.starts_at
            AND minute.starts_at < day.starts_at + 86400000
    )
