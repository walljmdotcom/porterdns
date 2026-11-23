SELECT
    scope_id
    , list
    , position
    , address
FROM dhcp_scope_addresses
ORDER BY scope_id, list, position
