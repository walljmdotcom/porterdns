SELECT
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
FROM zone_records
ORDER BY zone_id, position
