SELECT
    server_domain
    , ipv6_mode
    , udp_payload_size
    , default_record_ttl
    , default_ns_record_ttl
    , default_soa_record_ttl
    , responsible_person
    , use_soa_serial_date_scheme
    , min_soa_refresh
    , min_soa_retry
FROM settings_server
