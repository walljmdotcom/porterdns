UPDATE blocking_lists
SET
    name = $name
    , format = $format
    , entry_count = $entryCount
    , last_updated_at = $lastUpdatedAt
    , last_error = NULL
    , content = $content
WHERE id = $id
