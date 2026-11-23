UPDATE blocking_lists
SET
    name = $name
    , url = $url
    , enabled = $enabled
WHERE id = $id
