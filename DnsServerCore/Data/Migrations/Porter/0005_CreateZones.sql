-- The authoritative zones: what upstream kept in one file per zone under zones/. The server keeps each zone in memory
-- and writes it whole in one transaction: it deletes the zone's row, which takes every other row of the zone with it,
-- and inserts the zone again. Enums are the server's values, checked on load. A list's position is its order in
-- memory; an empty list has no rows. Times are Unix milliseconds.

-- There once the zones live here: upstream's zone files were imported, or there were none to import. Written in the
-- same transaction as the import, so a start that finds it never reads a zone file again, even when every zone has
-- since been deleted.
CREATE TABLE zone_import (
    id INTEGER PRIMARY KEY CHECK (id = 1)
    , imported_at INTEGER NOT NULL
) STRICT;

-- type is an AuthZoneType: 1 primary, 2 secondary, 3 stub, 4 forwarder. query_access, zone_transfer, notify, and
-- dynamic_update are AuthZoneQueryAccess, AuthZoneTransfer, AuthZoneNotify, and AuthZoneUpdate; a stub zone has no
-- transfer, notify, or update mode. The columns from expiry_at on hold what a secondary or stub zone keeps about its
-- copy: when it expires and, for a secondary zone, how it is fetched (primary_transfer_protocol is a
-- DnsTransportProtocol) and whether it is validated.
CREATE TABLE zones (
    id INTEGER PRIMARY KEY
    , name TEXT NOT NULL COLLATE NOCASE UNIQUE
    , type INTEGER NOT NULL
    , disabled INTEGER NOT NULL CHECK (disabled IN (0, 1))
    , last_modified_at INTEGER NOT NULL
    , query_access INTEGER NOT NULL
    , zone_transfer INTEGER
    , notify INTEGER
    , dynamic_update INTEGER
    , expiry_at INTEGER
    , primary_transfer_protocol INTEGER
    , primary_transfer_tsig_key_name TEXT
    , validate_zone INTEGER CHECK (validate_zone IN (0, 1))
    , validation_failed INTEGER CHECK (validation_failed IN (0, 1))
) STRICT;

-- The networks each access list allows or refuses: who may query the zone, transfer it, and update it.
CREATE TABLE zone_access (
    zone_id INTEGER NOT NULL REFERENCES zones (id) ON DELETE CASCADE
    , list TEXT NOT NULL CHECK (list IN ('query', 'transfer', 'update'))
    , position INTEGER NOT NULL
    , address BLOB NOT NULL
    , prefix_length INTEGER NOT NULL
    , deny INTEGER NOT NULL CHECK (deny IN (0, 1))
    , PRIMARY KEY (zone_id, list, position)
) STRICT;

-- The TSIG keys a zone transfer may be signed with, by name.
CREATE TABLE zone_transfer_tsig_keys (
    zone_id INTEGER NOT NULL REFERENCES zones (id) ON DELETE CASCADE
    , name TEXT NOT NULL
    , PRIMARY KEY (zone_id, name)
) STRICT;

-- The name servers a zone notifies besides its own.
CREATE TABLE zone_notify_name_servers (
    zone_id INTEGER NOT NULL REFERENCES zones (id) ON DELETE CASCADE
    , position INTEGER NOT NULL
    , address BLOB NOT NULL
    , PRIMARY KEY (zone_id, position)
) STRICT;

-- Which names and record types a dynamic update signed with each TSIG key may change. One row per type; a key with no
-- names has one row with no domain, and a name with no types one row with no type, so nothing the server holds is
-- dropped. record_type is a DnsResourceRecordType.
CREATE TABLE zone_update_policies (
    zone_id INTEGER NOT NULL REFERENCES zones (id) ON DELETE CASCADE
    , position INTEGER NOT NULL
    , tsig_key_name TEXT NOT NULL
    , domain TEXT
    , record_type INTEGER
    , PRIMARY KEY (zone_id, position)
    , CHECK ((domain IS NOT NULL) OR (record_type IS NULL))
) STRICT;

-- The servers a secondary or stub zone copies from: protocol is a DnsTransportProtocol, and address is the server as
-- it was given, such as 192.0.2.1, ns1.example.com:5353, or an https:// URL.
CREATE TABLE zone_primary_name_servers (
    zone_id INTEGER NOT NULL REFERENCES zones (id) ON DELETE CASCADE
    , position INTEGER NOT NULL
    , protocol INTEGER NOT NULL
    , address TEXT NOT NULL
    , PRIMARY KEY (zone_id, position)
) STRICT;

-- A signed primary zone's DNSSEC keys. algorithm, key_type, and state are DnssecAlgorithm, DnssecPrivateKeyType, and
-- DnssecPrivateKeyState. private_key is the key itself, unencrypted, in the form upstream's zone file wrote it after
-- the key's state: for RSA its size and parameters, for ECDSA D and the public point, for EdDSA its encoded form.
CREATE TABLE zone_dnssec_keys (
    zone_id INTEGER NOT NULL REFERENCES zones (id) ON DELETE CASCADE
    , position INTEGER NOT NULL
    , algorithm INTEGER NOT NULL
    , key_type INTEGER NOT NULL
    , state INTEGER NOT NULL
    , state_changed_at INTEGER NOT NULL
    , state_transition_by INTEGER NOT NULL
    , retiring INTEGER NOT NULL CHECK (retiring IN (0, 1))
    , rollover_days INTEGER NOT NULL
    , private_key BLOB NOT NULL
    , PRIMARY KEY (zone_id, position)
) STRICT;

-- Every record of a zone, at the apex and below it. type and class are the DNS values, ttl is seconds, and rdata is
-- the record data in DNS wire form with no length prefix, so every type, including one the server doesn't know,
-- comes back byte for byte. expiry_ttl is how many seconds after last_modified_at the record is deleted, or 0 for
-- never. soa_serial_date_scheme is set on SOA records only, and the svcb_auto_* hints on SVCB and HTTPS records only.
CREATE TABLE zone_records (
    zone_id INTEGER NOT NULL REFERENCES zones (id) ON DELETE CASCADE
    , position INTEGER NOT NULL
    , name TEXT NOT NULL
    , type INTEGER NOT NULL
    , class INTEGER NOT NULL
    , ttl INTEGER NOT NULL
    , rdata BLOB NOT NULL
    , disabled INTEGER NOT NULL CHECK (disabled IN (0, 1))
    , comments TEXT
    , last_modified_at INTEGER NOT NULL
    , expiry_ttl INTEGER NOT NULL
    , soa_serial_date_scheme INTEGER CHECK (soa_serial_date_scheme IN (0, 1))
    , svcb_auto_ipv4_hint INTEGER CHECK (svcb_auto_ipv4_hint IN (0, 1))
    , svcb_auto_ipv6_hint INTEGER CHECK (svcb_auto_ipv6_hint IN (0, 1))
    , PRIMARY KEY (zone_id, position)
) STRICT;

CREATE INDEX zone_records_zone_name_type ON zone_records (zone_id, name COLLATE NOCASE, type);

-- The glue addresses an NS record carries, as records in the same form as zone_records.
CREATE TABLE zone_record_glue (
    zone_id INTEGER NOT NULL
    , record_position INTEGER NOT NULL
    , position INTEGER NOT NULL
    , name TEXT NOT NULL
    , type INTEGER NOT NULL
    , class INTEGER NOT NULL
    , ttl INTEGER NOT NULL
    , rdata BLOB NOT NULL
    , PRIMARY KEY (zone_id, record_position, position)
    , FOREIGN KEY (zone_id, record_position) REFERENCES zone_records (zone_id, position) ON DELETE CASCADE
) STRICT;

-- The changes a zone keeps for incremental zone transfers, oldest first, as records. deleted_at is set on the SOA record
-- that opens each change: when that version of the zone was replaced, which is what ages the change out. Other records
-- have none.
CREATE TABLE zone_history (
    zone_id INTEGER NOT NULL REFERENCES zones (id) ON DELETE CASCADE
    , position INTEGER NOT NULL
    , name TEXT NOT NULL
    , type INTEGER NOT NULL
    , class INTEGER NOT NULL
    , ttl INTEGER NOT NULL
    , rdata BLOB NOT NULL
    , deleted_at INTEGER
    , PRIMARY KEY (zone_id, position)
) STRICT;
