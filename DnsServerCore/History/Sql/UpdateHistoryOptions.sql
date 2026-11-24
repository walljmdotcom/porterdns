UPDATE history_options
SET log_queries = $logQueries
    , query_days = $queryDays
    , stat_days = $statDays
    , hide_addresses = $hideAddresses
    , loki_url = $lokiUrl
