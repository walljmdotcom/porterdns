DELETE FROM stat_periods
WHERE
    span_minutes = $spanMinutes
    AND starts_at < $startsBefore
