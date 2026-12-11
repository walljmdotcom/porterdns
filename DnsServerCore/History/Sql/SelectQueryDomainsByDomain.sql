SELECT
    g.name
    , CAST(g.queries AS INTEGER) AS queries
    , CAST(g.devices AS INTEGER) AS devices
    , CAST(g.first_at AS INTEGER) AS first_at
    , CAST(g.last_at AS INTEGER) AS last_at
    , CAST(g.local AS INTEGER) AS local
    , CAST(g.resolved AS INTEGER) AS resolved
    , CAST(g.cached AS INTEGER) AS cached
    , CAST(g.blocked AS INTEGER) AS blocked
    , CAST(g.dropped AS INTEGER) AS dropped
    , q.blocked_source, q.blocked_list_id, q.blocked_rule_id, q.blocked_rule
FROM (
    SELECT
        name
        , count(*) AS queries
        , count(DISTINCT coalesce(device_id, client, hex(client_hash))) AS devices
        , min(at) AS first_at
        , max(at) AS last_at
        , sum(result = 0) AS local
        , sum(result = 1) AS resolved
        , sum(result = 2) AS cached
        , sum(result = 3) AS blocked
        , sum(result = 4) AS dropped
        , max(CASE WHEN result = 3 THEN id END) AS last_blocked_id
    FROM queries INDEXED BY queries_reversed_name
    WHERE reversed_name >= $nameFrom
        AND reversed_name < $nameBefore
        AND id >= $firstId
        AND id <= $lastId
        AND ($deviceId IS NULL OR device_id = $deviceId)
        AND ($result IS NULL OR result = $result)
        AND ($type IS NULL OR type = $type)
        AND ($rcode IS NULL OR rcode = $rcode)
        AND ($protocol IS NULL OR protocol = $protocol)
    GROUP BY name
    HAVING $afterQueries IS NULL
        OR count(*) < $afterQueries
        OR (count(*) = $afterQueries AND name > $afterName)
    ORDER BY count(*) DESC, name
    LIMIT $limit
) AS g
LEFT JOIN queries AS q ON q.id = g.last_blocked_id
ORDER BY g.queries DESC, g.name
