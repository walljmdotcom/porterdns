SELECT
    id
    , name
    , type
    , disabled
    , last_modified_at
    , query_access
    , zone_transfer
    , notify
    , dynamic_update
    , expiry_at
    , primary_transfer_protocol
    , primary_transfer_tsig_key_name
    , validate_zone
    , validation_failed
FROM zones
ORDER BY id
