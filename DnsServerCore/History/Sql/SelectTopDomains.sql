SELECT name, CAST(sum(queries) AS INTEGER) AS queries, CAST(sum(blocked) AS INTEGER) AS blocked
FROM (
    SELECT name, queries, blocked
    FROM domain_days
    WHERE day >= $daysFrom
        AND day < $daysBefore
    UNION ALL
    SELECT name, 1, result = 3
    FROM queries
    WHERE id >= $headFirstId
        AND id <= $headLastId
    UNION ALL
    SELECT name, 1, result = 3
    FROM queries
    WHERE id >= $tailFirstId
        AND id <= $tailLastId
)
GROUP BY name
ORDER BY queries DESC, name
LIMIT $limit
