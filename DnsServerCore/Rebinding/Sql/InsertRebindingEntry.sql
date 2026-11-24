INSERT INTO rebinding_entries (kind, value)
VALUES ($kind, $value)
ON CONFLICT (kind, value) DO NOTHING
