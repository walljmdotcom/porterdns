INSERT INTO blocking_group_lists (group_id, list_id)
VALUES ($groupId, $listId)
ON CONFLICT (group_id, list_id) DO NOTHING
