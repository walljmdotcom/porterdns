SELECT
    period_id
    , protocol
    , hits
FROM stat_protocols
WHERE period_id IN (
    SELECT id
    FROM stat_periods
    WHERE
        span_minutes = $spanMinutes
        AND starts_at >= $startsFrom
        AND starts_at < $startsBefore
)
