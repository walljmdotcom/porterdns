INSERT INTO stat_buckets (
    start, device_id, local, cached, resolved, blocked, dropped, no_error, nx_domain, server_failure, refused
)
SELECT
    starts_at - (starts_at % 900000)
    , ''
    , sum(authoritative)
    , sum(cached)
    , sum(recursive)
    , sum(blocked)
    , sum(dropped)
    , sum(no_error)
    , sum(nx_domain)
    , sum(server_failure)
    , sum(refused)
FROM stat_periods
WHERE span_minutes = 1
GROUP BY starts_at - (starts_at % 900000)
