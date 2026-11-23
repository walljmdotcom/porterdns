INSERT INTO stat_periods (
    span_minutes
    , starts_at
    , queries
    , no_error
    , server_failure
    , nx_domain
    , refused
    , authoritative
    , recursive
    , cached
    , blocked
    , dropped
    , clients
)
VALUES (
    $spanMinutes
    , $startsAt
    , $queries
    , $noError
    , $serverFailure
    , $nxDomain
    , $refused
    , $authoritative
    , $recursive
    , $cached
    , $blocked
    , $dropped
    , $clients
)
RETURNING id
