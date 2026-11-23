DELETE FROM blocking_groups
WHERE
    id = $id
    AND built_in = 0
