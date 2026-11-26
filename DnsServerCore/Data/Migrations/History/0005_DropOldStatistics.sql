-- The per-minute and daily statistics upstream's stat files were imported into, and the marker of their copy into the
-- 15-minute buckets. The stat files now import straight into the buckets, which every chart reads, so nothing writes
-- or reads these. stats_import stays: it marks that the files were imported.
DROP TABLE stat_clients;
DROP TABLE stat_protocols;
DROP TABLE stat_query_types;
DROP TABLE stat_domains;
DROP TABLE stat_periods;
DROP TABLE history_import;
