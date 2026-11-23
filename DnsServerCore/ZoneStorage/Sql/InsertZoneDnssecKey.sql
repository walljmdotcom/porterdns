INSERT INTO zone_dnssec_keys (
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
)
VALUES (
    $zoneId
    , $position
    , $algorithm
    , $keyType
    , $state
    , $stateChangedAt
    , $stateTransitionBy
    , $retiring
    , $rolloverDays
    , $privateKey
)
