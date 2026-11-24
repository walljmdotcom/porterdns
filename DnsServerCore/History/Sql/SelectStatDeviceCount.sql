SELECT CAST(count(DISTINCT device_id) AS INTEGER)
FROM stat_buckets
WHERE start >= $from
    AND start < $before
    AND device_id <> ''
