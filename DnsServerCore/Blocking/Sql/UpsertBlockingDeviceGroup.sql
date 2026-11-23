INSERT INTO blocking_device_groups (device_id, group_id)
VALUES ($deviceId, $groupId)
ON CONFLICT (device_id) DO UPDATE SET group_id = excluded.group_id
