INSERT INTO dhcp_leases (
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
)
VALUES (
    $scopeId
    , $reservation
    , $clientIdentifierType
    , $clientIdentifier
    , $type
    , $hostName
    , $hardwareAddress
    , $address
    , $comments
    , $obtainedAt
    , $expiresAt
)
