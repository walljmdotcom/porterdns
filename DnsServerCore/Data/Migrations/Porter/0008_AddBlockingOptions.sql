-- Blocking's own options, in one row. update_interval_hours is how long a list's download is good for before the
-- server downloads it again, and 0 never downloads again. How a blocked name is answered is in settings_blocking.
CREATE TABLE blocking_options (
    id INTEGER PRIMARY KEY CHECK (id = 1)
    , update_interval_hours INTEGER NOT NULL
) STRICT;

INSERT INTO blocking_options (id, update_interval_hours)
VALUES (1, 24);
