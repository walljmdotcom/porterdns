INSERT INTO vendor_registry (
    id
    , refresh_interval_days
    , refreshed_at
    , stored_at
    , last_error
    , failures
    , last_failure_at
)
VALUES (1, $refreshIntervalDays, $refreshedAt, $storedAt, $lastError, $failures, $lastFailureAt)
ON CONFLICT (id) DO UPDATE SET
    refresh_interval_days = excluded.refresh_interval_days
    , refreshed_at = excluded.refreshed_at
    , stored_at = excluded.stored_at
    , last_error = excluded.last_error
    , failures = excluded.failures
    , last_failure_at = excluded.last_failure_at
