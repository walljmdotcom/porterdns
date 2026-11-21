-- The device registry. Times are Unix milliseconds UTC. console_name is the name given in the console; the other
-- names are what DHCP and reverse DNS said.
CREATE TABLE devices (
    id TEXT NOT NULL PRIMARY KEY
    , mac BLOB UNIQUE
    , console_name TEXT
    , dhcp_name TEXT
    , reverse_dns_name TEXT
    , reverse_dns_address BLOB
    , reverse_dns_checked_at INTEGER
    , first_seen_at INTEGER NOT NULL
    , last_seen_at INTEGER NOT NULL
) STRICT;

-- A device's addresses, position 0 the most recent.
CREATE TABLE device_addresses (
    device_id TEXT NOT NULL REFERENCES devices (id) ON DELETE CASCADE
    , position INTEGER NOT NULL
    , address BLOB NOT NULL
    , PRIMARY KEY (device_id, position)
) STRICT;
