UPDATE blocking_rules
SET
    action = $action
    , value = $value
    , group_id = $groupId
    , device_id = $deviceId
    , comment = $comment
WHERE id = $id
