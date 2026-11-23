SELECT
    zone_id
    , record_position
    , position
    , name
    , type
    , class
    , ttl
    , rdata
FROM zone_record_glue
ORDER BY zone_id, record_position, position
