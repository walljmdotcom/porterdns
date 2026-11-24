SELECT id
FROM queries
WHERE at < $at
ORDER BY at DESC, id DESC
LIMIT 1
