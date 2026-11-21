-- The vendor registry's schedule and its last download. Times are Unix milliseconds UTC. One row, written whole.
CREATE TABLE vendor_registry (
    id INTEGER PRIMARY KEY CHECK (id = 1)
    , refresh_interval_days INTEGER NOT NULL
    , refreshed_at INTEGER
    , stored_at INTEGER
    , last_error TEXT
    , failures INTEGER NOT NULL
    , last_failure_at INTEGER
) STRICT;

-- The last download that changed the table, one gzipped IEEE file per registry (MA-L, MA-M, MA-S, IAB, CID).
CREATE TABLE vendor_registry_files (
    registry TEXT NOT NULL PRIMARY KEY
    , csv_gzip BLOB NOT NULL
) STRICT;
