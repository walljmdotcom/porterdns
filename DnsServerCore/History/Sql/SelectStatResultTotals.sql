SELECT
    CAST(sum(local) AS INTEGER) AS local
    , CAST(sum(cached) AS INTEGER) AS cached
    , CAST(sum(resolved) AS INTEGER) AS resolved
    , CAST(sum(blocked) AS INTEGER) AS blocked
    , CAST(sum(dropped) AS INTEGER) AS dropped
FROM stat_buckets
WHERE start >= $from
    AND start < $before
    AND ($deviceId IS NULL OR device_id = $deviceId)
