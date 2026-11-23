SELECT
    period_id
    , address
    , udp_hits
    , other_hits
FROM stat_clients
WHERE period_id IN (
    SELECT id
    FROM stat_periods
    WHERE
        span_minutes = $spanMinutes
        AND starts_at >= $startsFrom
        AND starts_at < $startsBefore
)
