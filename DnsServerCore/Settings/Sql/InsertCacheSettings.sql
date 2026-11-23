INSERT INTO settings_cache (
    id
    , save_to_disk
    , serve_stale
    , serve_stale_ttl
    , serve_stale_answer_ttl
    , serve_stale_reset_ttl
    , serve_stale_max_wait_ms
    , maximum_entries
    , minimum_record_ttl
    , maximum_record_ttl
    , negative_record_ttl
    , failure_record_ttl
    , prefetch
    , prefetch_eligibility
    , prefetch_trigger
)
VALUES (
    1
    , $saveToDisk
    , $serveStale
    , $serveStaleTtl
    , $serveStaleAnswerTtl
    , $serveStaleResetTtl
    , $serveStaleMaxWaitMs
    , $maximumEntries
    , $minimumRecordTtl
    , $maximumRecordTtl
    , $negativeRecordTtl
    , $failureRecordTtl
    , $prefetch
    , $prefetchEligibility
    , $prefetchTrigger
)
