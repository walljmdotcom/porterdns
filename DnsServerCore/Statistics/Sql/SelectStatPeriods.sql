SELECT
    id
    , starts_at
    , queries
    , no_error
    , server_failure
    , nx_domain
    , refused
    , authoritative
    , recursive
    , cached
    , blocked
    , dropped
    , clients
FROM stat_periods
WHERE
    span_minutes = $spanMinutes
    AND starts_at >= $startsFrom
    AND starts_at < $startsBefore
ORDER BY starts_at
