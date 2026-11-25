SELECT result, CAST(count(*) AS INTEGER) AS queries
FROM queries
WHERE device_id = $deviceId
    AND id >= $firstId
    AND id <= $lastId
    AND ($type IS NULL OR type = $type)
    AND ($rcode IS NULL OR rcode = $rcode)
    AND ($protocol IS NULL OR protocol = $protocol)
GROUP BY result
