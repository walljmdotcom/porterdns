SELECT name, CAST(count(*) AS INTEGER) AS queries, CAST(sum(result = 3) AS INTEGER) AS blocked
FROM queries
WHERE id >= $firstId
    AND id <= $lastId
    AND ($deviceId IS NULL OR device_id = $deviceId)
GROUP BY name
ORDER BY queries DESC, name
LIMIT $limit
