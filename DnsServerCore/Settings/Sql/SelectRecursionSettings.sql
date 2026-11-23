SELECT
    mode
    , dnssec_validation
    , qname_minimization
    , randomize_name
    , locally_served_zones
    , retries
    , timeout_ms
    , concurrency
    , max_stack_count
FROM settings_recursion
