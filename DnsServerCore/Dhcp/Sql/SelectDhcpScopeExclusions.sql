SELECT
    scope_id
    , position
    , starting_address
    , ending_address
FROM dhcp_scope_exclusions
ORDER BY scope_id, position
