SELECT
    id
    , content
FROM blocking_lists
WHERE content IS NOT NULL
ORDER BY id
