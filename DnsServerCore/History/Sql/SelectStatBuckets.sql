SELECT
    start
    , CAST(sum(local) AS INTEGER) AS local
    , CAST(sum(cached) AS INTEGER) AS cached
    , CAST(sum(resolved) AS INTEGER) AS resolved
    , CAST(sum(blocked) AS INTEGER) AS blocked
    , CAST(sum(dropped) AS INTEGER) AS dropped
    , CAST(sum(no_error) AS INTEGER) AS no_error
    , CAST(sum(nx_domain) AS INTEGER) AS nx_domain
    , CAST(sum(server_failure) AS INTEGER) AS server_failure
    , CAST(sum(refused) AS INTEGER) AS refused
FROM stat_buckets
WHERE start >= $from
    AND start < $before
    AND ($deviceId IS NULL OR device_id = $deviceId)
GROUP BY start
ORDER BY start
