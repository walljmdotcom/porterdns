SELECT
    zone_id
    , position
    , algorithm
    , key_type
    , state
    , state_changed_at
    , state_transition_by
    , retiring
    , rollover_days
    , private_key
FROM zone_dnssec_keys
ORDER BY zone_id, position
