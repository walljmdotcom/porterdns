-- The DHCP scopes: what upstream kept in one file per scope under scopes/, plus the addresses clients declined, which
-- upstream kept in memory. The server keeps each scope in memory and writes it whole in one transaction: it deletes the
-- scope's row, which takes every other row of the scope with it, and inserts the scope again. A list's position is its
-- order in memory; an empty list has no rows. Addresses are IPv4, as 4 bytes. Times are Unix milliseconds.

-- There once the scopes live here: upstream's scope files were imported, or there were none to import. Written in the
-- same transaction as the import, so a start that finds it never reads a scope file again, even when every scope has
-- since been deleted.
CREATE TABLE dhcp_import (
    id INTEGER PRIMARY KEY CHECK (id = 1)
    , imported_at INTEGER NOT NULL
) STRICT;

-- A lease lasts lease_time_days, lease_time_hours, and lease_time_minutes together. dns_ttl is seconds. The addresses
-- with no value are options the scope doesn't send. use_this_dns_server sends the server's own address in the scope's
-- network as the DNS server, and such a scope has no 'dns' rows in dhcp_scope_addresses.
CREATE TABLE dhcp_scopes (
    id INTEGER PRIMARY KEY
    , name TEXT NOT NULL UNIQUE
    , enabled INTEGER NOT NULL CHECK (enabled IN (0, 1))
    , starting_address BLOB NOT NULL
    , ending_address BLOB NOT NULL
    , subnet_mask BLOB NOT NULL
    , lease_time_days INTEGER NOT NULL
    , lease_time_hours INTEGER NOT NULL
    , lease_time_minutes INTEGER NOT NULL
    , offer_delay_ms INTEGER NOT NULL
    , ping_check_enabled INTEGER NOT NULL CHECK (ping_check_enabled IN (0, 1))
    , ping_check_timeout_ms INTEGER NOT NULL
    , ping_check_retries INTEGER NOT NULL
    , domain_name TEXT
    , dns_updates INTEGER NOT NULL CHECK (dns_updates IN (0, 1))
    , dns_overwrite_for_dynamic_lease INTEGER NOT NULL CHECK (dns_overwrite_for_dynamic_lease IN (0, 1))
    , dns_ttl INTEGER NOT NULL
    , server_address BLOB
    , server_host_name TEXT
    , boot_file_name TEXT
    , router_address BLOB
    , use_this_dns_server INTEGER NOT NULL CHECK (use_this_dns_server IN (0, 1))
    , allow_only_reserved_leases INTEGER NOT NULL CHECK (allow_only_reserved_leases IN (0, 1))
    , block_locally_administered_mac_addresses INTEGER NOT NULL
        CHECK (block_locally_administered_mac_addresses IN (0, 1))
    , ignore_client_identifier_option INTEGER NOT NULL CHECK (ignore_client_identifier_option IN (0, 1))
) STRICT;

-- The server addresses a scope hands out: DNS, WINS, NTP, CAPWAP access controllers, and TFTP.
CREATE TABLE dhcp_scope_addresses (
    scope_id INTEGER NOT NULL REFERENCES dhcp_scopes (id) ON DELETE CASCADE
    , list TEXT NOT NULL CHECK (list IN ('dns', 'wins', 'ntp', 'capwap', 'tftp'))
    , position INTEGER NOT NULL
    , address BLOB NOT NULL
    , PRIMARY KEY (scope_id, list, position)
) STRICT;

-- The domain names a scope hands out: its search list, and NTP servers given by name.
CREATE TABLE dhcp_scope_names (
    scope_id INTEGER NOT NULL REFERENCES dhcp_scopes (id) ON DELETE CASCADE
    , list TEXT NOT NULL CHECK (list IN ('search', 'ntp'))
    , position INTEGER NOT NULL
    , name TEXT NOT NULL
    , PRIMARY KEY (scope_id, list, position)
) STRICT;

CREATE TABLE dhcp_scope_static_routes (
    scope_id INTEGER NOT NULL REFERENCES dhcp_scopes (id) ON DELETE CASCADE
    , position INTEGER NOT NULL
    , destination BLOB NOT NULL
    , subnet_mask BLOB NOT NULL
    , router BLOB NOT NULL
    , PRIMARY KEY (scope_id, position)
) STRICT;

-- The vendor specific information sent to clients of each vendor class. An empty class answers every client.
CREATE TABLE dhcp_scope_vendor_info (
    scope_id INTEGER NOT NULL REFERENCES dhcp_scopes (id) ON DELETE CASCADE
    , position INTEGER NOT NULL
    , vendor_class_identifier TEXT NOT NULL
    , information BLOB NOT NULL
    , PRIMARY KEY (scope_id, position)
    , UNIQUE (scope_id, vendor_class_identifier)
) STRICT;

-- Options sent as given: code is the DHCP option code and value its bytes.
CREATE TABLE dhcp_scope_options (
    scope_id INTEGER NOT NULL REFERENCES dhcp_scopes (id) ON DELETE CASCADE
    , position INTEGER NOT NULL
    , code INTEGER NOT NULL
    , value BLOB NOT NULL
    , PRIMARY KEY (scope_id, position)
) STRICT;

-- Address ranges inside the scope's range that are never leased.
CREATE TABLE dhcp_scope_exclusions (
    scope_id INTEGER NOT NULL REFERENCES dhcp_scopes (id) ON DELETE CASCADE
    , position INTEGER NOT NULL
    , starting_address BLOB NOT NULL
    , ending_address BLOB NOT NULL
    , PRIMARY KEY (scope_id, position)
) STRICT;

-- A scope's reservations (reservation 1) and the leases its clients hold (reservation 0). A client is known by its
-- client identifier: the identifier's type byte and its bytes, which for most clients are 1 and the MAC address. type
-- is a LeaseType: 1 dynamic, 2 reserved. A reservation's times are when it was made.
CREATE TABLE dhcp_leases (
    scope_id INTEGER NOT NULL REFERENCES dhcp_scopes (id) ON DELETE CASCADE
    , reservation INTEGER NOT NULL CHECK (reservation IN (0, 1))
    , client_identifier_type INTEGER NOT NULL
    , client_identifier BLOB NOT NULL
    , type INTEGER NOT NULL
    , host_name TEXT
    , hardware_address BLOB NOT NULL
    , address BLOB NOT NULL
    , comments TEXT
    , obtained_at INTEGER NOT NULL
    , expires_at INTEGER NOT NULL
    , PRIMARY KEY (scope_id, reservation, client_identifier_type, client_identifier)
) STRICT;

-- Addresses clients declined because another host answered on them, kept out of the pool until returns_at.
CREATE TABLE dhcp_declined_addresses (
    scope_id INTEGER NOT NULL REFERENCES dhcp_scopes (id) ON DELETE CASCADE
    , address BLOB NOT NULL
    , returns_at INTEGER NOT NULL
    , PRIMARY KEY (scope_id, address)
) STRICT;
