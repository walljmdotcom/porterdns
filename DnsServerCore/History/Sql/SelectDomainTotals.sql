SELECT
    CAST(count(*) AS INTEGER) AS queries
    , CAST(count(DISTINCT coalesce(device_id, client, hex(client_hash))) AS INTEGER) AS clients
    , CAST(sum(result = 3) AS INTEGER) AS blocked
FROM queries
WHERE reversed_name >= $nameFrom
    AND reversed_name < $nameBefore
    AND id >= $firstId
    AND id <= $lastId
