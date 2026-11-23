SELECT
    scope_id
    , position
    , code
    , value
FROM dhcp_scope_options
ORDER BY scope_id, position
