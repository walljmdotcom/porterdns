SELECT
    zone_id
    , list
    , position
    , address
    , prefix_length
    , deny
FROM zone_access
ORDER BY zone_id, list, position
