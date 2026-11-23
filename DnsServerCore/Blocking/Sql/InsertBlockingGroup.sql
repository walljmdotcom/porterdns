INSERT INTO blocking_groups (name, built_in)
VALUES ($name, 0)
RETURNING id
