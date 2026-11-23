INSERT INTO settings_recursion (
    id
    , mode
    , dnssec_validation
    , qname_minimization
    , randomize_name
    , locally_served_zones
    , retries
    , timeout_ms
    , concurrency
    , max_stack_count
)
VALUES (
    1
    , $mode
    , $dnssecValidation
    , $qnameMinimization
    , $randomizeName
    , $locallyServedZones
    , $retries
    , $timeoutMs
    , $concurrency
    , $maxStackCount
)
