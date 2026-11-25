SELECT name, CAST(count(*) AS INTEGER) AS queries, CAST(max(id) AS INTEGER) AS last_id
FROM queries
WHERE device_id = $deviceId
    AND id >= $firstId
    AND id <= $lastId
    AND result = 3
GROUP BY name
ORDER BY queries DESC, name
LIMIT $limit
