SELECT
    id
    , action
    , kind
    , value
    , group_id
    , device_id
    , comment
    , created_at
FROM blocking_rules
ORDER BY id
