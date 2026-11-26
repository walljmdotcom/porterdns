-- 30 days of query history at about 150,000 queries a day, and a year of 15-minute buckets, for 40 devices.
PRAGMA journal_mode = WAL;
PRAGMA synchronous = OFF;
BEGIN;

CREATE TEMP TABLE knobs AS
SELECT CAST(strftime('%s', 'now') AS INTEGER) * 1000 AS now_ms, 4500000 AS n, 576 AS step_ms;

WITH RECURSIVE seq(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM seq WHERE i < (SELECT n FROM knobs)),
-- Materialized, or SQLite flattens it and draws a new random() for each reference to a column.
rows AS MATERIALIZED (
    SELECT
        i
        , (abs(random()) % 100000) * (abs(random()) % 100000) / 100000 AS idx
        , abs(random()) % 100 AS p
        , abs(random()) % 1000 AS q
        , abs(random()) % 10 AS t
        , (abs(random()) % 40) * (abs(random()) % 40) / 40 + 1 AS dev
    FROM seq
)
INSERT INTO queries (
    id, at, device_id, client, client_hash, name, reversed_name, type, result, rcode, protocol, duration_us, answer
    , blocked_source, blocked_list_id, blocked_rule_id, blocked_rule, via
)
SELECT
    i
    , (SELECT now_ms FROM knobs) - ((SELECT n FROM knobs) - i) * (SELECT step_ms FROM knobs)
    , printf('dev%02d', dev)
    , '192.168.1.' || dev
    , NULL
    , 'h' || idx || '.d' || (idx % 2000) || '.com'
    , 'com.d' || (idx % 2000) || '.h' || idx || '.'
    , CASE WHEN t < 6 THEN 1 WHEN t < 9 THEN 28 ELSE 65 END
    , CASE WHEN p < 2 THEN 0 WHEN p < 27 THEN 1 WHEN p < 87 THEN 2 ELSE 3 END
    , CASE WHEN q < 30 THEN 3 WHEN q < 31 THEN 2 ELSE 0 END
    , 0
    , 200 + abs(random()) % 20000
    , CASE WHEN p < 87 THEN '[{"type":"A","ttl":300,"data":"198.51.100.1"}]' END
    , CASE WHEN p >= 87 THEN 0 END
    , CASE WHEN p >= 87 THEN 1 END
    , NULL
    , CASE WHEN p >= 87 THEN 'd' || (idx % 2000) || '.com' END
    , CASE WHEN p BETWEEN 2 AND 26 THEN '127.0.0.1:5399' END
FROM rows;

WITH RECURSIVE buckets(k) AS (SELECT 0 UNION ALL SELECT k + 1 FROM buckets WHERE k < 365 * 96 - 1),
devs(d) AS (SELECT 1 UNION ALL SELECT d + 1 FROM devs WHERE d < 40)
INSERT INTO stat_buckets (
    start, device_id, local, cached, resolved, blocked, dropped, no_error, nx_domain, server_failure, refused
)
SELECT
    ((SELECT now_ms FROM knobs) / 900000 - k) * 900000
    , printf('dev%02d', d)
    , 1, 25, 10, 5, 0, 39, 2, 0, 0
FROM buckets, devs;

COMMIT;
