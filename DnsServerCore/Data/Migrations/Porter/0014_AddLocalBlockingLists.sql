-- A list's source is an http or https address, or with local set, the name of a file in the config folder's
-- blocklists folder.
ALTER TABLE blocking_lists RENAME COLUMN url TO source;

ALTER TABLE blocking_lists ADD COLUMN local INTEGER NOT NULL DEFAULT 0 CHECK (local IN (0, 1));
