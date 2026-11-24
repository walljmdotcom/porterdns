-- With resolve_from_root 1 the server resolves from the root servers and keeps its list of forwarders unused, so
-- turning the switch off again brings them back. With no forwarders listed it resolves from the root either way.
ALTER TABLE settings_forwarding
ADD COLUMN resolve_from_root INTEGER NOT NULL DEFAULT 0 CHECK (resolve_from_root IN (0, 1));
