SELECT result, CAST(count(*) AS INTEGER) AS queries
FROM queries
WHERE id >= $firstId
    AND id <= $lastId
    AND ($deviceId IS NULL OR device_id = $deviceId)
    AND ($nameFrom IS NULL OR (reversed_name >= $nameFrom AND reversed_name < $nameBefore))
    AND ($type IS NULL OR type = $type)
    AND ($rcode IS NULL OR rcode = $rcode)
    AND ($protocol IS NULL OR protocol = $protocol)
GROUP BY result
