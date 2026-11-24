SELECT
    id, at, device_id, client, name, type, result, rcode, protocol, duration_us, answer
    , blocked_source, blocked_list_id, blocked_rule_id, blocked_rule, via
FROM queries
WHERE device_id = $deviceId
    AND id >= $firstId
    AND id <= $lastId
    AND ($nameFrom IS NULL OR (reversed_name >= $nameFrom AND reversed_name < $nameBefore))
    AND ($result IS NULL OR result = $result)
    AND ($type IS NULL OR type = $type)
    AND ($rcode IS NULL OR rcode = $rcode)
    AND ($protocol IS NULL OR protocol = $protocol)
ORDER BY id DESC
LIMIT $limit
