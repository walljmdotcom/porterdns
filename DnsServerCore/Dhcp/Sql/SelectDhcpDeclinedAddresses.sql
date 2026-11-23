SELECT
    scope_id
    , address
    , returns_at
FROM dhcp_declined_addresses
ORDER BY scope_id, address
