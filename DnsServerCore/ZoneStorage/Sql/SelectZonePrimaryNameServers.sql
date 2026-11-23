SELECT
    zone_id
    , position
    , protocol
    , address
FROM zone_primary_name_servers
ORDER BY zone_id, position
