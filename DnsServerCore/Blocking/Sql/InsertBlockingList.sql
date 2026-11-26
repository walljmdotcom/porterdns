INSERT INTO blocking_lists (name, source, local, action, enabled, format, entry_count)
VALUES ($name, $source, $local, $action, $enabled, 0, 0)
RETURNING id
