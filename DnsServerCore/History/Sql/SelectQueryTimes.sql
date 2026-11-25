SELECT
    CAST((SELECT min(at) FROM queries) AS INTEGER) AS first_at
    , CAST((SELECT max(at) FROM queries) AS INTEGER) AS last_at
