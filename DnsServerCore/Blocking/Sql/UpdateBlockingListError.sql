UPDATE blocking_lists
SET last_error = $lastError
WHERE id = $id
