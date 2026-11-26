SELECT
    id
    , name
    , source
    , local
    , action
    , enabled
    , format
    , entry_count
    , last_updated_at
    , last_error
FROM blocking_lists
ORDER BY id
