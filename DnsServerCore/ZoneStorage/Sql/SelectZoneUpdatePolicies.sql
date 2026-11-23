SELECT
    zone_id
    , position
    , tsig_key_name
    , domain
    , record_type
FROM zone_update_policies
ORDER BY zone_id, position
