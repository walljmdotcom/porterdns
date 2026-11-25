-- The query rows summed per UTC day and name, so the names asked for or blocked most over many days are read from a
-- row per day and name instead of every query. day is the Unix milliseconds of the day's UTC midnight. It counts the
-- rows the queries table holds, dropped ones too, and is written in the transaction that writes them. blocked counts
-- the blocked ones, and last_blocked_id is the newest of those, whose list or rule stands for the rest.
CREATE TABLE domain_days (
    day INTEGER NOT NULL
    , name TEXT NOT NULL
    , queries INTEGER NOT NULL
    , blocked INTEGER NOT NULL
    , last_blocked_id INTEGER
    , PRIMARY KEY (day, name)
) STRICT, WITHOUT ROWID;

INSERT INTO domain_days (day, name, queries, blocked, last_blocked_id)
SELECT
    at - (at % 86400000)
    , name
    , count(*)
    , sum(result = 3)
    , max(CASE WHEN result = 3 THEN id END)
FROM queries
GROUP BY at - (at % 86400000), name;
