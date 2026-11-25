INSERT INTO domain_days (day, name, queries, blocked, last_blocked_id)
VALUES ($day, $name, $queries, $blocked, $lastBlockedId)
ON CONFLICT (day, name) DO UPDATE SET
    queries = queries + excluded.queries
    , blocked = blocked + excluded.blocked
    , last_blocked_id = coalesce(
        max(last_blocked_id, excluded.last_blocked_id), last_blocked_id, excluded.last_blocked_id
    )
