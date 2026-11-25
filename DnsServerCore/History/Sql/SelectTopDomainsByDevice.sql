SELECT name, CAST(count(*) AS INTEGER) AS queries, CAST(sum(result = 3) AS INTEGER) AS blocked
FROM queries
WHERE device_id = $deviceId
    AND id >= $firstId
    AND id <= $lastId
GROUP BY name
ORDER BY queries DESC, name
LIMIT $limit
