INSERT INTO blocking_import (id, imported_at)
VALUES (1, $importedAt)
ON CONFLICT (id) DO NOTHING
