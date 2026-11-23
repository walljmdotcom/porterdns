SELECT
    scope_id
    , position
    , destination
    , subnet_mask
    , router
FROM dhcp_scope_static_routes
ORDER BY scope_id, position
