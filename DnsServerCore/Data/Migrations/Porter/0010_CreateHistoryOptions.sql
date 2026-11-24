-- What history.db keeps, in one row. query_days and stat_days are how long query rows and statistics are kept, and 0
-- keeps them forever. hide_addresses stores a keyed hash in place of each client's address and device, and
-- address_key is that hash's key, made here and never shown. loki_url is where the server log is also sent, and ''
-- sends it nowhere.
CREATE TABLE history_options (
    id INTEGER PRIMARY KEY CHECK (id = 1)
    , log_queries INTEGER NOT NULL CHECK (log_queries IN (0, 1))
    , query_days INTEGER NOT NULL
    , stat_days INTEGER NOT NULL
    , hide_addresses INTEGER NOT NULL CHECK (hide_addresses IN (0, 1))
    , address_key BLOB NOT NULL
    , loki_url TEXT NOT NULL
) STRICT;

INSERT INTO history_options (id, log_queries, query_days, stat_days, hide_addresses, address_key, loki_url)
VALUES (1, 1, 30, 365, 0, randomblob(32), '');
