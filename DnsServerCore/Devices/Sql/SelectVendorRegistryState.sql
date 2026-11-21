SELECT
    refresh_interval_days
    , refreshed_at
    , stored_at
    , last_error
    , failures
    , last_failure_at
FROM vendor_registry
WHERE id = 1
