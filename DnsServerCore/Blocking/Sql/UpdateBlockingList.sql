UPDATE blocking_lists
SET
    name = $name
    , source = $source
    , local = $local
    , enabled = $enabled
WHERE id = $id
