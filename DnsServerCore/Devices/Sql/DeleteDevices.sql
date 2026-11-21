DELETE FROM devices
WHERE id IN (SELECT value FROM json_each($ids))
