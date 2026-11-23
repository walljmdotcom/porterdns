SELECT
    scope_id
    , reservation
    , client_identifier_type
    , client_identifier
    , type
    , host_name
    , hardware_address
    , address
    , comments
    , obtained_at
    , expires_at
FROM dhcp_leases
ORDER BY scope_id, reservation, client_identifier_type, client_identifier
