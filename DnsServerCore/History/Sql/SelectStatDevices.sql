SELECT
    device_id
    , CAST(sum(local + cached + resolved + blocked + dropped) AS INTEGER) AS queries
    , CAST(sum(blocked) AS INTEGER) AS blocked
FROM stat_buckets
WHERE start >= $from
    AND start < $before
    AND device_id <> ''
GROUP BY device_id
ORDER BY queries DESC, device_id
LIMIT $limit
