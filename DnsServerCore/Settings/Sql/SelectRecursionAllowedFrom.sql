SELECT
    position
    , address
    , prefix_length
    , deny
FROM settings_recursion_allowed_from
ORDER BY position
