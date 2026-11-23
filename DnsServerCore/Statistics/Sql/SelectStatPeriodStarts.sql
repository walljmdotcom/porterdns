SELECT starts_at
FROM stat_periods
WHERE span_minutes = $spanMinutes
ORDER BY starts_at
