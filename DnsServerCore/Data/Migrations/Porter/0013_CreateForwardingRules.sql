-- Forwarding rules: names that go to forwarders of their own, for every client or for the clients in some networks.
-- Upstream had these as the Advanced Forwarding app. A rule's id is its place in the list, from 1.

-- There once the rules live here: the app's config was imported, or there was none to import.
CREATE TABLE forwarding_rules_import (
    id INTEGER PRIMARY KEY CHECK (id = 1)
    , imported_at INTEGER NOT NULL
) STRICT;

CREATE TABLE forwarding_rules (
    id INTEGER PRIMARY KEY
    , enabled INTEGER NOT NULL CHECK (enabled IN (0, 1))
) STRICT;

-- domain is a lower-case name, which matches itself and the names under it; *.name, which matches only the names
-- under it; or *, which matches every name the server doesn't serve itself.
CREATE TABLE forwarding_rule_domains (
    rule_id INTEGER NOT NULL REFERENCES forwarding_rules (id) ON DELETE CASCADE
    , position INTEGER NOT NULL
    , domain TEXT NOT NULL
    , PRIMARY KEY (rule_id, position)
) STRICT, WITHOUT ROWID;

-- The clients a rule is for. A rule with no networks is for every client.
CREATE TABLE forwarding_rule_networks (
    rule_id INTEGER NOT NULL REFERENCES forwarding_rules (id) ON DELETE CASCADE
    , position INTEGER NOT NULL
    , network TEXT NOT NULL
    , PRIMARY KEY (rule_id, position)
) STRICT, WITHOUT ROWID;

-- protocol is a DnsTransportProtocol, and address a name server address in the engine's form.
CREATE TABLE forwarding_rule_forwarders (
    rule_id INTEGER NOT NULL REFERENCES forwarding_rules (id) ON DELETE CASCADE
    , position INTEGER NOT NULL
    , protocol INTEGER NOT NULL
    , address TEXT NOT NULL
    , dnssec_validation INTEGER NOT NULL CHECK (dnssec_validation IN (0, 1))
    , PRIMARY KEY (rule_id, position)
) STRICT, WITHOUT ROWID;
