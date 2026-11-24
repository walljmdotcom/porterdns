SELECT name, CAST(count(*) AS INTEGER) AS queries, CAST(max(id) AS INTEGER) AS last_id
FROM queries
WHERE id >= $firstId
    AND id <= $lastId
    AND result = 3
    AND ($deviceId IS NULL OR device_id = $deviceId)
GROUP BY name
ORDER BY queries DESC, name
LIMIT $limit
