-- Rebinding protection: answers from the internet that point into private networks are dropped, for names outside
-- the private domains. It starts turned off, with the private ranges filled in so turning it on is one switch.
-- imported is 1 once the settings of upstream's DNS Rebinding Protection app were looked for, found or not.
CREATE TABLE rebinding_options (
    id INTEGER PRIMARY KEY CHECK (id = 1)
    , enabled INTEGER NOT NULL CHECK (enabled IN (0, 1))
    , imported INTEGER NOT NULL CHECK (imported IN (0, 1))
) STRICT;

INSERT INTO rebinding_options (id, enabled, imported)
VALUES (1, 0, 0);

-- kind is 0 for a private network, 1 for a private domain, whose names may point into those networks, and 2 for a
-- network of clients the protection leaves alone.
CREATE TABLE rebinding_entries (
    kind INTEGER NOT NULL
    , value TEXT NOT NULL
    , PRIMARY KEY (kind, value)
) STRICT, WITHOUT ROWID;

INSERT INTO rebinding_entries (kind, value)
VALUES
    (0, '10.0.0.0/8')
    , (0, '127.0.0.0/8')
    , (0, '172.16.0.0/12')
    , (0, '192.168.0.0/16')
    , (0, '169.254.0.0/16')
    , (0, 'fc00::/7')
    , (0, 'fe80::/10')
    , (1, 'home.arpa');
