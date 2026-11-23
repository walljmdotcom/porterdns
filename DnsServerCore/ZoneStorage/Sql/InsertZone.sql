INSERT INTO zones (
    name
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
)
VALUES (
    $name
    , $type
    , $disabled
    , $lastModifiedAt
    , $queryAccess
    , $zoneTransfer
    , $notify
    , $dynamicUpdate
    , $expiryAt
    , $primaryTransferProtocol
    , $primaryTransferTsigKeyName
    , $validateZone
    , $validationFailed
)
RETURNING id
