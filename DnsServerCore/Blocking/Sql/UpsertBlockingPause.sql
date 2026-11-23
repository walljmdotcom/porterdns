INSERT INTO blocking_pause (id, until)
VALUES (1, $until)
ON CONFLICT (id) DO UPDATE SET until = excluded.until
