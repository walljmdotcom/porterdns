SELECT
    period_id
    , type
    , hits
FROM stat_query_types
WHERE period_id IN (
    SELECT id
    FROM stat_periods
    WHERE
        span_minutes = $spanMinutes
        AND starts_at >= $startsFrom
        AND starts_at < $startsBefore
)
