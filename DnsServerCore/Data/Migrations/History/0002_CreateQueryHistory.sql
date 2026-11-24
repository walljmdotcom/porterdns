-- The query log, and the statistics the console charts. Times are Unix milliseconds, in UTC.

-- There once the buckets hold what the older per-minute statistics held: they were copied in, or there were none.
CREATE TABLE history_import (
    id INTEGER PRIMARY KEY CHECK (id = 1)
    , imported_at INTEGER NOT NULL
) STRICT;

-- One row per query answered. Ids are given out by the server in the order queries finish, so a higher id is a later
-- query, and a page is read by id without a sort.
--
-- device_id is the device's id in porter.db, and client its address. Both are null, and client_hash set, when history
-- hides addresses: the hash is a keyed one of the address, so one client's rows can be told apart from another's
-- without saying who it is. name is in lower case, and reversed_name is its labels in reverse order with a dot after
-- each (ad.example.com is com.example.ad.), so a name and its subdomains are one range of an index.
--
-- type is the DNS record type's number, rcode the response code's, protocol a DnsTransportProtocol. result is 0 for
-- an answer from a zone here, 1 resolved, 2 from the cache, 3 blocked. answer is a JSON array of the first records
-- of the answer, each { type, ttl, data }. blocked_source is 0 for a list, 1 a rule, 2 a pattern rule, 3 the
-- upstream resolver, and null for a block Porter's own blocking didn't make. via is the forwarder that answered.
CREATE TABLE queries (
    id INTEGER PRIMARY KEY
    , at INTEGER NOT NULL
    , device_id TEXT
    , client TEXT
    , client_hash BLOB
    , name TEXT NOT NULL
    , reversed_name TEXT NOT NULL
    , type INTEGER NOT NULL
    , result INTEGER NOT NULL
    , rcode INTEGER NOT NULL
    , protocol INTEGER NOT NULL
    , duration_us INTEGER NOT NULL
    , answer TEXT
    , blocked_source INTEGER
    , blocked_list_id INTEGER
    , blocked_rule_id INTEGER
    , blocked_rule TEXT
    , via TEXT
) STRICT;

CREATE INDEX queries_at ON queries (at);
CREATE INDEX queries_device ON queries (device_id, id);
CREATE INDEX queries_reversed_name ON queries (reversed_name, id);

-- Counts per 15 minutes and device. start is when the 15 minutes begin. device_id is '' for clients that aren't a
-- known device, and for every client while history hides addresses. A query is one of local, cached, resolved,
-- blocked, or dropped, and the response code counts are of the answered ones.
CREATE TABLE stat_buckets (
    start INTEGER NOT NULL
    , device_id TEXT NOT NULL
    , local INTEGER NOT NULL
    , cached INTEGER NOT NULL
    , resolved INTEGER NOT NULL
    , blocked INTEGER NOT NULL
    , dropped INTEGER NOT NULL
    , no_error INTEGER NOT NULL
    , nx_domain INTEGER NOT NULL
    , server_failure INTEGER NOT NULL
    , refused INTEGER NOT NULL
    , PRIMARY KEY (start, device_id)
) STRICT, WITHOUT ROWID;
