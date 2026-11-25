SELECT name, CAST(sum(blocked) AS INTEGER) AS queries, CAST(max(last_id) AS INTEGER) AS last_id
FROM (
    SELECT name, blocked, last_blocked_id AS last_id
    FROM domain_days
    WHERE day >= $daysFrom
        AND day < $daysBefore
        AND blocked > 0
    UNION ALL
    SELECT name, 1, id
    FROM queries
    WHERE id >= $headFirstId
        AND id <= $headLastId
        AND result = 3
    UNION ALL
    SELECT name, 1, id
    FROM queries
    WHERE id >= $tailFirstId
        AND id <= $tailLastId
        AND result = 3
)
GROUP BY name
ORDER BY queries DESC, name
LIMIT $limit
