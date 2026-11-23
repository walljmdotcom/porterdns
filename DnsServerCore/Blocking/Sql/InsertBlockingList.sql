INSERT INTO blocking_lists (name, url, action, enabled, format, entry_count)
VALUES ($name, $url, $action, $enabled, 0, 0)
RETURNING id
