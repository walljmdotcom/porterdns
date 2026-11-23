-- Blocking: the lists Porter downloads, the groups of devices that use them, the rules people add, and pauses.
-- Times are Unix milliseconds UTC. An action is 0 to block and 1 to allow. The numbers carry no CHECK that zero would
-- fail, because the command validators run each insert with every number zero.

-- Everyone is the group of every device that is in no other, and can't be deleted.
CREATE TABLE blocking_groups (
    id INTEGER PRIMARY KEY
    , name TEXT NOT NULL UNIQUE COLLATE NOCASE
    , built_in INTEGER NOT NULL CHECK (built_in IN (0, 1))
) STRICT;

INSERT INTO blocking_groups (id, name, built_in)
VALUES (1, 'Everyone', 1);

-- A list at a URL. content is the last good download, gzipped, kept so a start needs no network. format is a
-- BlockListFormat (0 domains, 1 hosts, 2 Adblock, 3 regex) and, with entry_count, says what that download held.
-- last_error is why the latest download failed, and NULL once one succeeds.
CREATE TABLE blocking_lists (
    id INTEGER PRIMARY KEY
    , name TEXT NOT NULL
    , url TEXT NOT NULL UNIQUE
    , action INTEGER NOT NULL CHECK (action IN (0, 1))
    , enabled INTEGER NOT NULL CHECK (enabled IN (0, 1))
    , format INTEGER NOT NULL
    , entry_count INTEGER NOT NULL
    , last_updated_at INTEGER
    , last_error TEXT
    , content BLOB
) STRICT;

CREATE TABLE blocking_group_lists (
    group_id INTEGER NOT NULL REFERENCES blocking_groups (id) ON DELETE CASCADE
    , list_id INTEGER NOT NULL REFERENCES blocking_lists (id) ON DELETE CASCADE
    , PRIMARY KEY (group_id, list_id)
) STRICT, WITHOUT ROWID;

CREATE INDEX blocking_group_lists_list ON blocking_group_lists (list_id);

-- A rule applies to everyone when group_id and device_id are both NULL, and otherwise to the one that is set. kind is
-- 0 for a domain and 1 for a pattern. value is the domain in lower case, with *. in front for subdomains only, or the
-- regular expression.
CREATE TABLE blocking_rules (
    id INTEGER PRIMARY KEY
    , action INTEGER NOT NULL CHECK (action IN (0, 1))
    , kind INTEGER NOT NULL CHECK (kind IN (0, 1))
    , value TEXT NOT NULL
    , group_id INTEGER REFERENCES blocking_groups (id) ON DELETE CASCADE
    , device_id TEXT REFERENCES devices (id) ON DELETE CASCADE
    , comment TEXT
    , created_at INTEGER NOT NULL
    , CHECK (group_id IS NULL OR device_id IS NULL)
) STRICT;

-- One rule of an action, kind, and value at each scope.
CREATE UNIQUE INDEX blocking_rules_scope
ON blocking_rules (action, kind, value, ifnull(group_id, 0), ifnull(device_id, ''));

CREATE INDEX blocking_rules_group ON blocking_rules (group_id);

CREATE INDEX blocking_rules_device ON blocking_rules (device_id);

-- The group a device is in. A device with no row is in Everyone.
CREATE TABLE blocking_device_groups (
    device_id TEXT NOT NULL PRIMARY KEY REFERENCES devices (id) ON DELETE CASCADE
    , group_id INTEGER NOT NULL REFERENCES blocking_groups (id) ON DELETE CASCADE
) STRICT, WITHOUT ROWID;

CREATE INDEX blocking_device_groups_group ON blocking_device_groups (group_id);

-- A row while blocking is paused for the whole network. until is NULL for a pause that lasts until someone resumes.
CREATE TABLE blocking_pause (
    id INTEGER PRIMARY KEY CHECK (id = 1)
    , until INTEGER
) STRICT;

-- A row while blocking is paused for one device.
CREATE TABLE blocking_device_pauses (
    device_id TEXT NOT NULL PRIMARY KEY REFERENCES devices (id) ON DELETE CASCADE
    , until INTEGER NOT NULL
) STRICT, WITHOUT ROWID;
