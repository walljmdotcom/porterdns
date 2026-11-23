UPDATE blocking_lists
SET
    format = 0
    , entry_count = 0
    , last_updated_at = NULL
    , last_error = NULL
    , content = NULL
WHERE id = $id
