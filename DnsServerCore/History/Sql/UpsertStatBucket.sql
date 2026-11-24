INSERT INTO stat_buckets (
    start, device_id, local, cached, resolved, blocked, dropped, no_error, nx_domain, server_failure, refused
)
VALUES (
    $start, $deviceId, $local, $cached, $resolved, $blocked, $dropped, $noError, $nxDomain, $serverFailure, $refused
)
ON CONFLICT (start, device_id) DO UPDATE SET
    local = local + excluded.local
    , cached = cached + excluded.cached
    , resolved = resolved + excluded.resolved
    , blocked = blocked + excluded.blocked
    , dropped = dropped + excluded.dropped
    , no_error = no_error + excluded.no_error
    , nx_domain = nx_domain + excluded.nx_domain
    , server_failure = server_failure + excluded.server_failure
    , refused = refused + excluded.refused
