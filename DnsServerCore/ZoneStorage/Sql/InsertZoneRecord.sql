INSERT INTO zone_records (
    zone_id
    , position
    , name
    , type
    , class
    , ttl
    , rdata
    , disabled
    , comments
    , last_modified_at
    , expiry_ttl
    , soa_serial_date_scheme
    , svcb_auto_ipv4_hint
    , svcb_auto_ipv6_hint
)
VALUES (
    $zoneId
    , $position
    , $name
    , $type
    , $recordClass
    , $ttl
    , $rdata
    , $disabled
    , $comments
    , $lastModifiedAt
    , $expiryTtl
    , $soaSerialDateScheme
    , $svcbAutoIpv4Hint
    , $svcbAutoIpv6Hint
)
