-- A query the server sent no answer to gets a row too, with result 4, dropped. It has no response code, so rcode
-- becomes nullable. SQLite can't take NOT NULL off a column, so the table is made again and its rows copied across.
--
-- The columns read as 0002 describes them, but for rcode, which is null only for a dropped query. A dropped query
-- also has no answer and no via.
CREATE TABLE queries_new (
    id INTEGER PRIMARY KEY
    , at INTEGER NOT NULL
    , device_id TEXT
    , client TEXT
    , client_hash BLOB
    , name TEXT NOT NULL
    , reversed_name TEXT NOT NULL
    , type INTEGER NOT NULL
    , result INTEGER NOT NULL
    , rcode INTEGER
    , protocol INTEGER NOT NULL
    , duration_us INTEGER NOT NULL
    , answer TEXT
    , blocked_source INTEGER
    , blocked_list_id INTEGER
    , blocked_rule_id INTEGER
    , blocked_rule TEXT
    , via TEXT
) STRICT;

INSERT INTO queries_new (
    id, at, device_id, client, client_hash, name, reversed_name, type, result, rcode, protocol, duration_us, answer
    , blocked_source, blocked_list_id, blocked_rule_id, blocked_rule, via
)
SELECT
    id, at, device_id, client, client_hash, name, reversed_name, type, result, rcode, protocol, duration_us, answer
    , blocked_source, blocked_list_id, blocked_rule_id, blocked_rule, via
FROM queries;

DROP TABLE queries;

ALTER TABLE queries_new RENAME TO queries;

CREATE INDEX queries_at ON queries (at);
CREATE INDEX queries_device ON queries (device_id, id);
CREATE INDEX queries_reversed_name ON queries (reversed_name, id);
