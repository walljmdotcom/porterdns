-- The server's settings: what upstream kept in dns.config, webservice.config, and log.config, and the certificates
-- Porter makes or is given. The server keeps them in memory and writes them whole in one transaction: it deletes the
-- settings row, which takes every other row here with it, and inserts everything again. So the settings row is there
-- exactly when the rest is, and a section row missing beside it means the data is damaged. Enums are the server's
-- values. A list's position is its order in memory; an empty list has no rows. Network lists hold the network address
-- and prefix length, and access lists add whether a match is refused.

CREATE TABLE settings (
    id INTEGER PRIMARY KEY CHECK (id = 1)
) STRICT;

-- The DNS server's name, its zone defaults, and how it answers. ipv6_mode is an IPv6Mode.
CREATE TABLE settings_server (
    id INTEGER PRIMARY KEY CHECK (id = 1) REFERENCES settings (id) ON DELETE CASCADE
    , server_domain TEXT NOT NULL
    , ipv6_mode INTEGER NOT NULL
    , udp_payload_size INTEGER NOT NULL
    , default_record_ttl INTEGER NOT NULL
    , default_ns_record_ttl INTEGER NOT NULL
    , default_soa_record_ttl INTEGER NOT NULL
    , responsible_person TEXT
    , use_soa_serial_date_scheme INTEGER NOT NULL CHECK (use_soa_serial_date_scheme IN (0, 1))
    , min_soa_refresh INTEGER NOT NULL
    , min_soa_retry INTEGER NOT NULL
) STRICT;

-- The addresses and ports the DNS listeners bind. None means every address on port 53.
CREATE TABLE settings_server_listen_endpoints (
    settings_id INTEGER NOT NULL DEFAULT 1 REFERENCES settings (id) ON DELETE CASCADE
    , position INTEGER NOT NULL
    , address BLOB NOT NULL
    , port INTEGER NOT NULL
    , PRIMARY KEY (settings_id, position)
) STRICT;

CREATE TABLE settings_server_transfer_networks (
    settings_id INTEGER NOT NULL DEFAULT 1 REFERENCES settings (id) ON DELETE CASCADE
    , position INTEGER NOT NULL
    , address BLOB NOT NULL
    , prefix_length INTEGER NOT NULL
    , PRIMARY KEY (settings_id, position)
) STRICT;

CREATE TABLE settings_server_notify_networks (
    settings_id INTEGER NOT NULL DEFAULT 1 REFERENCES settings (id) ON DELETE CASCADE
    , position INTEGER NOT NULL
    , address BLOB NOT NULL
    , prefix_length INTEGER NOT NULL
    , PRIMARY KEY (settings_id, position)
) STRICT;

-- mode is a DnsServerRecursion.
CREATE TABLE settings_recursion (
    id INTEGER PRIMARY KEY CHECK (id = 1) REFERENCES settings (id) ON DELETE CASCADE
    , mode INTEGER NOT NULL
    , dnssec_validation INTEGER NOT NULL CHECK (dnssec_validation IN (0, 1))
    , qname_minimization INTEGER NOT NULL CHECK (qname_minimization IN (0, 1))
    , randomize_name INTEGER NOT NULL CHECK (randomize_name IN (0, 1))
    , locally_served_zones INTEGER NOT NULL CHECK (locally_served_zones IN (0, 1))
    , retries INTEGER NOT NULL
    , timeout_ms INTEGER NOT NULL
    , concurrency INTEGER NOT NULL
    , max_stack_count INTEGER NOT NULL
) STRICT;

CREATE TABLE settings_recursion_allowed_from (
    settings_id INTEGER NOT NULL DEFAULT 1 REFERENCES settings (id) ON DELETE CASCADE
    , position INTEGER NOT NULL
    , address BLOB NOT NULL
    , prefix_length INTEGER NOT NULL
    , deny INTEGER NOT NULL CHECK (deny IN (0, 1))
    , PRIMARY KEY (settings_id, position)
) STRICT;

-- TTLs are seconds.
CREATE TABLE settings_cache (
    id INTEGER PRIMARY KEY CHECK (id = 1) REFERENCES settings (id) ON DELETE CASCADE
    , save_to_disk INTEGER NOT NULL CHECK (save_to_disk IN (0, 1))
    , serve_stale INTEGER NOT NULL CHECK (serve_stale IN (0, 1))
    , serve_stale_ttl INTEGER NOT NULL
    , serve_stale_answer_ttl INTEGER NOT NULL
    , serve_stale_reset_ttl INTEGER NOT NULL
    , serve_stale_max_wait_ms INTEGER NOT NULL
    , maximum_entries INTEGER NOT NULL
    , minimum_record_ttl INTEGER NOT NULL
    , maximum_record_ttl INTEGER NOT NULL
    , negative_record_ttl INTEGER NOT NULL
    , failure_record_ttl INTEGER NOT NULL
    , prefetch INTEGER NOT NULL CHECK (prefetch IN (0, 1))
    , prefetch_eligibility INTEGER NOT NULL
    , prefetch_trigger INTEGER NOT NULL
) STRICT;

-- DNS over TLS, HTTPS, and QUIC, plain-HTTP DNS, and the PROXY protocol listeners. The certificate is named by its
-- path, as the API sets it, and its bytes are in settings_certificates under 'dns'. The password is kept as given,
-- since loading the certificate needs it.
CREATE TABLE settings_encrypted_dns (
    id INTEGER PRIMARY KEY CHECK (id = 1) REFERENCES settings (id) ON DELETE CASCADE
    , dot INTEGER NOT NULL CHECK (dot IN (0, 1))
    , dot_port INTEGER NOT NULL
    , doh INTEGER NOT NULL CHECK (doh IN (0, 1))
    , doh_port INTEGER NOT NULL
    , doh3 INTEGER NOT NULL CHECK (doh3 IN (0, 1))
    , doq INTEGER NOT NULL CHECK (doq IN (0, 1))
    , doq_port INTEGER NOT NULL
    , plain_http_doh INTEGER NOT NULL CHECK (plain_http_doh IN (0, 1))
    , plain_http_doh_port INTEGER NOT NULL
    , plain_http_doh_unix_socket_enabled INTEGER NOT NULL CHECK (plain_http_doh_unix_socket_enabled IN (0, 1))
    , plain_http_doh_unix_socket TEXT
    , doh_unix_socket_enabled INTEGER NOT NULL CHECK (doh_unix_socket_enabled IN (0, 1))
    , doh_unix_socket TEXT
    , doh_help_redirect INTEGER NOT NULL CHECK (doh_help_redirect IN (0, 1))
    , proxy_protocol_udp INTEGER NOT NULL CHECK (proxy_protocol_udp IN (0, 1))
    , proxy_protocol_udp_port INTEGER NOT NULL
    , proxy_protocol_tcp INTEGER NOT NULL CHECK (proxy_protocol_tcp IN (0, 1))
    , proxy_protocol_tcp_port INTEGER NOT NULL
    , client_subnet_from_proxies INTEGER NOT NULL CHECK (client_subnet_from_proxies IN (0, 1))
    , certificate_path TEXT
    , certificate_password TEXT
    , real_ip_header TEXT NOT NULL
) STRICT;

CREATE TABLE settings_encrypted_dns_trusted_proxies (
    settings_id INTEGER NOT NULL DEFAULT 1 REFERENCES settings (id) ON DELETE CASCADE
    , position INTEGER NOT NULL
    , address BLOB NOT NULL
    , prefix_length INTEGER NOT NULL
    , deny INTEGER NOT NULL CHECK (deny IN (0, 1))
    , PRIMARY KEY (settings_id, position)
) STRICT;

CREATE TABLE settings_rate_limiting (
    id INTEGER PRIMARY KEY CHECK (id = 1) REFERENCES settings (id) ON DELETE CASCADE
    , sample_minutes INTEGER NOT NULL
    , udp_truncation_percent INTEGER NOT NULL
) STRICT;

-- The most queries per minute from one address block. family is 4 or 6, and position is the order within it.
CREATE TABLE settings_rate_limits (
    settings_id INTEGER NOT NULL DEFAULT 1 REFERENCES settings (id) ON DELETE CASCADE
    , family INTEGER NOT NULL CHECK (family IN (4, 6))
    , position INTEGER NOT NULL
    , prefix_length INTEGER NOT NULL
    , udp_per_minute INTEGER NOT NULL
    , tcp_per_minute INTEGER NOT NULL
    , PRIMARY KEY (settings_id, family, position)
    , UNIQUE (settings_id, family, prefix_length)
) STRICT;

CREATE TABLE settings_rate_limit_bypass_networks (
    settings_id INTEGER NOT NULL DEFAULT 1 REFERENCES settings (id) ON DELETE CASCADE
    , position INTEGER NOT NULL
    , address BLOB NOT NULL
    , prefix_length INTEGER NOT NULL
    , PRIMARY KEY (settings_id, position)
) STRICT;

-- secret is the base64 shared secret, kept as given, since signing and checking a message needs it. algorithm is a
-- TsigAlgorithm.
CREATE TABLE settings_tsig_keys (
    settings_id INTEGER NOT NULL DEFAULT 1 REFERENCES settings (id) ON DELETE CASCADE
    , position INTEGER NOT NULL
    , name TEXT NOT NULL
    , secret TEXT NOT NULL
    , algorithm INTEGER NOT NULL
    , PRIMARY KEY (settings_id, position)
    , UNIQUE (settings_id, name)
) STRICT;

-- Low-level settings: sockets, timeouts, resolver threads, and EDNS client subnet. Times are milliseconds and buffer
-- sizes KiB. A client subnet override is an address and prefix length, or two NULLs.
CREATE TABLE settings_tuning (
    id INTEGER PRIMARY KEY CHECK (id = 1) REFERENCES settings (id) ON DELETE CASCADE
    , udp_socket_pool INTEGER NOT NULL CHECK (udp_socket_pool IN (0, 1))
    , client_timeout_ms INTEGER NOT NULL
    , tcp_send_timeout_ms INTEGER NOT NULL
    , tcp_receive_timeout_ms INTEGER NOT NULL
    , quic_idle_timeout_ms INTEGER NOT NULL
    , quic_max_inbound_streams INTEGER NOT NULL
    , listen_backlog INTEGER NOT NULL
    , udp_send_buffer_kb INTEGER NOT NULL
    , udp_receive_buffer_kb INTEGER NOT NULL
    , max_concurrent_resolutions_per_core INTEGER NOT NULL
    , client_subnet INTEGER NOT NULL CHECK (client_subnet IN (0, 1))
    , client_subnet_ipv4_prefix_length INTEGER NOT NULL
    , client_subnet_ipv6_prefix_length INTEGER NOT NULL
    , client_subnet_ipv4_override_address BLOB
    , client_subnet_ipv4_override_prefix_length INTEGER
    , client_subnet_ipv6_override_address BLOB
    , client_subnet_ipv6_override_prefix_length INTEGER
    , CHECK ((client_subnet_ipv4_override_address IS NULL) = (client_subnet_ipv4_override_prefix_length IS NULL))
    , CHECK ((client_subnet_ipv6_override_address IS NULL) = (client_subnet_ipv6_override_prefix_length IS NULL))
) STRICT;

-- The networks outbound queries are sent from.
CREATE TABLE settings_tuning_ipv4_source_networks (
    settings_id INTEGER NOT NULL DEFAULT 1 REFERENCES settings (id) ON DELETE CASCADE
    , position INTEGER NOT NULL
    , address BLOB NOT NULL
    , prefix_length INTEGER NOT NULL
    , PRIMARY KEY (settings_id, position)
) STRICT;

CREATE TABLE settings_tuning_ipv6_source_networks (
    settings_id INTEGER NOT NULL DEFAULT 1 REFERENCES settings (id) ON DELETE CASCADE
    , position INTEGER NOT NULL
    , address BLOB NOT NULL
    , prefix_length INTEGER NOT NULL
    , PRIMARY KEY (settings_id, position)
) STRICT;

-- Ports the outbound UDP socket pool never uses.
CREATE TABLE settings_tuning_udp_excluded_ports (
    settings_id INTEGER NOT NULL DEFAULT 1 REFERENCES settings (id) ON DELETE CASCADE
    , position INTEGER NOT NULL
    , port INTEGER NOT NULL
    , PRIMARY KEY (settings_id, position)
) STRICT;

-- The built-in blocking. type is a DnsServerBlockingType; answer_ttl is seconds.
CREATE TABLE settings_blocking (
    id INTEGER PRIMARY KEY CHECK (id = 1) REFERENCES settings (id) ON DELETE CASCADE
    , enabled INTEGER NOT NULL CHECK (enabled IN (0, 1))
    , allow_txt_report INTEGER NOT NULL CHECK (allow_txt_report IN (0, 1))
    , type INTEGER NOT NULL
    , answer_ttl INTEGER NOT NULL
) STRICT;

CREATE TABLE settings_blocking_bypass_networks (
    settings_id INTEGER NOT NULL DEFAULT 1 REFERENCES settings (id) ON DELETE CASCADE
    , position INTEGER NOT NULL
    , address BLOB NOT NULL
    , prefix_length INTEGER NOT NULL
    , PRIMARY KEY (settings_id, position)
) STRICT;

-- The addresses a blocked name answers with when type is CustomAddress.
CREATE TABLE settings_blocking_custom_addresses (
    settings_id INTEGER NOT NULL DEFAULT 1 REFERENCES settings (id) ON DELETE CASCADE
    , position INTEGER NOT NULL
    , address BLOB NOT NULL
    , PRIMARY KEY (settings_id, position)
) STRICT;

-- How the server forwards, and the proxy it reaches forwarders and downloads through. proxy_type is a NetProxyType;
-- with 0 (none) the other proxy columns are NULL. The proxy password is kept as given, since the server sends it.
CREATE TABLE settings_forwarding (
    id INTEGER PRIMARY KEY CHECK (id = 1) REFERENCES settings (id) ON DELETE CASCADE
    , concurrent INTEGER NOT NULL CHECK (concurrent IN (0, 1))
    , retries INTEGER NOT NULL
    , timeout_ms INTEGER NOT NULL
    , concurrency INTEGER NOT NULL
    , proxy_type INTEGER NOT NULL
    , proxy_address TEXT
    , proxy_port INTEGER
    , proxy_username TEXT
    , proxy_password TEXT
    , CHECK ((proxy_username IS NULL) = (proxy_password IS NULL))
) STRICT;

-- protocol is a DnsTransportProtocol, and address is the forwarder as it was written.
CREATE TABLE settings_forwarders (
    settings_id INTEGER NOT NULL DEFAULT 1 REFERENCES settings (id) ON DELETE CASCADE
    , position INTEGER NOT NULL
    , protocol INTEGER NOT NULL
    , address TEXT NOT NULL
    , PRIMARY KEY (settings_id, position)
) STRICT;

-- Hosts and networks reached without the proxy.
CREATE TABLE settings_forwarding_proxy_bypass (
    settings_id INTEGER NOT NULL DEFAULT 1 REFERENCES settings (id) ON DELETE CASCADE
    , position INTEGER NOT NULL
    , value TEXT NOT NULL
    , PRIMARY KEY (settings_id, position)
) STRICT;

-- Which DNS events reach the server log, and how long statistics files are kept.
CREATE TABLE settings_query_logging (
    id INTEGER PRIMARY KEY CHECK (id = 1) REFERENCES settings (id) ON DELETE CASCADE
    , log_resolver_errors INTEGER NOT NULL CHECK (log_resolver_errors IN (0, 1))
    , log_queries INTEGER NOT NULL CHECK (log_queries IN (0, 1))
    , in_memory_stats INTEGER NOT NULL CHECK (in_memory_stats IN (0, 1))
    , max_stat_file_days INTEGER NOT NULL
) STRICT;

-- The server log. logging_type is a LoggingType, and folder is relative to the config folder unless absolute.
CREATE TABLE settings_server_log (
    id INTEGER PRIMARY KEY CHECK (id = 1) REFERENCES settings (id) ON DELETE CASCADE
    , logging_type INTEGER NOT NULL
    , folder TEXT NOT NULL
    , no_stack_trace INTEGER NOT NULL CHECK (no_stack_trace IN (0, 1))
    , max_log_file_days INTEGER NOT NULL
    , use_local_time INTEGER NOT NULL CHECK (use_local_time IN (0, 1))
) STRICT;

-- The web console's listeners. The certificate file is named by its path, as the API sets it, and its bytes are in
-- settings_certificates under 'console'; a self-signed one is under 'console-self-signed'. The password is kept as
-- given, since loading the certificate needs it.
CREATE TABLE settings_console (
    id INTEGER PRIMARY KEY CHECK (id = 1) REFERENCES settings (id) ON DELETE CASCADE
    , http_port INTEGER NOT NULL
    , https_port INTEGER NOT NULL
    , http_unix_socket_enabled INTEGER NOT NULL CHECK (http_unix_socket_enabled IN (0, 1))
    , http_unix_socket TEXT
    , https_unix_socket_enabled INTEGER NOT NULL CHECK (https_unix_socket_enabled IN (0, 1))
    , https_unix_socket TEXT
    , https INTEGER NOT NULL CHECK (https IN (0, 1))
    , http3 INTEGER NOT NULL CHECK (http3 IN (0, 1))
    , redirect_http INTEGER NOT NULL CHECK (redirect_http IN (0, 1))
    , self_signed INTEGER NOT NULL CHECK (self_signed IN (0, 1))
    , certificate_path TEXT
    , certificate_password TEXT
    , real_ip_header TEXT NOT NULL
    , frame_ancestors TEXT NOT NULL
) STRICT;

-- None means every address.
CREATE TABLE settings_console_listen_addresses (
    settings_id INTEGER NOT NULL DEFAULT 1 REFERENCES settings (id) ON DELETE CASCADE
    , position INTEGER NOT NULL
    , address BLOB NOT NULL
    , PRIMARY KEY (settings_id, position)
) STRICT;

CREATE TABLE settings_console_trusted_proxies (
    settings_id INTEGER NOT NULL DEFAULT 1 REFERENCES settings (id) ON DELETE CASCADE
    , position INTEGER NOT NULL
    , address BLOB NOT NULL
    , prefix_length INTEGER NOT NULL
    , deny INTEGER NOT NULL CHECK (deny IN (0, 1))
    , PRIMARY KEY (settings_id, position)
) STRICT;

-- PKCS #12 certificates, as read once from the file a setting names or as Porter made them, so a start needs no
-- file. source_modified_at is when the file last changed as of that read; a newer file is read again. A file's
-- password is beside its path in the section that names it, and a self-signed certificate has none.
CREATE TABLE settings_certificates (
    settings_id INTEGER NOT NULL DEFAULT 1 REFERENCES settings (id) ON DELETE CASCADE
    , name TEXT NOT NULL CHECK (name IN ('console', 'console-self-signed', 'dns'))
    , pkcs12 BLOB NOT NULL
    , source_modified_at INTEGER
    , PRIMARY KEY (settings_id, name)
) STRICT;
