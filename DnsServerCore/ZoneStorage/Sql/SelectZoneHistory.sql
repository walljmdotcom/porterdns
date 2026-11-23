SELECT
    zone_id
    , position
    , name
    , type
    , class
    , ttl
    , rdata
    , deleted_at
FROM zone_history
ORDER BY zone_id, position
