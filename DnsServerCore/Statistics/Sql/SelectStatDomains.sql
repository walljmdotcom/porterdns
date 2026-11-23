SELECT
    period_id
    , blocked
    , name
    , hits
FROM stat_domains
WHERE period_id IN (
    SELECT id
    FROM stat_periods
    WHERE
        span_minutes = $spanMinutes
        AND starts_at >= $startsFrom
        AND starts_at < $startsBefore
)
