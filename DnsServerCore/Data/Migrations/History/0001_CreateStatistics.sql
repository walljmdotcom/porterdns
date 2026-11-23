-- The statistics behind the charts: what upstream kept under stats/, one file of 60 minute counters per hour and one
-- file of a day's summary per day. A period is one minute's counts or one day's. An hour's counts are the sum of its
-- minutes. A day's summary is summed from its minutes once the day is over, and keeps only its top domains and clients.
-- Times are Unix milliseconds, in UTC.

-- There once the statistics live here: upstream's stat files were imported, or there were none to import. Written in
-- the same transaction as the import, so a start that finds it never reads a stat file again.
CREATE TABLE stats_import (
    id INTEGER PRIMARY KEY CHECK (id = 1)
    , imported_at INTEGER NOT NULL
) STRICT;

-- span_minutes is 1 for a minute and 1440 for a day. No CHECK holds it to those, because the command validators run
-- each insert with every number zero. A minute with no queries has no row. clients counts the clients seen in the
-- period, which in a day's summary can pass the rows it keeps in stat_clients.
CREATE TABLE stat_periods (
    id INTEGER PRIMARY KEY
    , span_minutes INTEGER NOT NULL
    , starts_at INTEGER NOT NULL
    , queries INTEGER NOT NULL
    , no_error INTEGER NOT NULL
    , server_failure INTEGER NOT NULL
    , nx_domain INTEGER NOT NULL
    , refused INTEGER NOT NULL
    , authoritative INTEGER NOT NULL
    , recursive INTEGER NOT NULL
    , cached INTEGER NOT NULL
    , blocked INTEGER NOT NULL
    , dropped INTEGER NOT NULL
    , clients INTEGER NOT NULL
    , UNIQUE (span_minutes, starts_at)
) STRICT;

-- The names asked for in a period, in lower case: those answered without an error (blocked 0) and those blocked
-- (blocked 1).
CREATE TABLE stat_domains (
    period_id INTEGER NOT NULL REFERENCES stat_periods (id) ON DELETE CASCADE
    , blocked INTEGER NOT NULL CHECK (blocked IN (0, 1))
    , name TEXT NOT NULL
    , hits INTEGER NOT NULL
    , PRIMARY KEY (period_id, blocked, name)
) STRICT, WITHOUT ROWID;

-- type is the DNS record type's number.
CREATE TABLE stat_query_types (
    period_id INTEGER NOT NULL REFERENCES stat_periods (id) ON DELETE CASCADE
    , type INTEGER NOT NULL
    , hits INTEGER NOT NULL
    , PRIMARY KEY (period_id, type)
) STRICT, WITHOUT ROWID;

-- protocol is a DnsTransportProtocol: 0 UDP, 1 TCP, 2 TLS, 3 HTTPS, 5 QUIC.
CREATE TABLE stat_protocols (
    period_id INTEGER NOT NULL REFERENCES stat_periods (id) ON DELETE CASCADE
    , protocol INTEGER NOT NULL
    , hits INTEGER NOT NULL
    , PRIMARY KEY (period_id, protocol)
) STRICT, WITHOUT ROWID;

-- A client's queries over UDP and over every other protocol. address is 4 or 16 bytes.
CREATE TABLE stat_clients (
    period_id INTEGER NOT NULL REFERENCES stat_periods (id) ON DELETE CASCADE
    , address BLOB NOT NULL
    , udp_hits INTEGER NOT NULL
    , other_hits INTEGER NOT NULL
    , PRIMARY KEY (period_id, address)
) STRICT, WITHOUT ROWID;
