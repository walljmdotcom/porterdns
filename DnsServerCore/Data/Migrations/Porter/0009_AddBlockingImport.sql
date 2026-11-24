-- There once blocking lives here: upstream's allowed.config, blocked.config, blocklist.config, and the Advanced
-- Blocking app's config were imported, or there were none to import. Written in the same transaction as the import,
-- so a start that finds it never reads those files again.
CREATE TABLE blocking_import (
    id INTEGER PRIMARY KEY CHECK (id = 1)
    , imported_at INTEGER NOT NULL
) STRICT;
