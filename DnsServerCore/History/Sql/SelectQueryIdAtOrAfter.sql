SELECT id
FROM queries
WHERE at >= $at
ORDER BY at, id
LIMIT 1
