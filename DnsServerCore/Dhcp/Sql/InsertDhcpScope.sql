INSERT INTO dhcp_scopes (
    name
    , enabled
    , starting_address
    , ending_address
    , subnet_mask
    , lease_time_days
    , lease_time_hours
    , lease_time_minutes
    , offer_delay_ms
    , ping_check_enabled
    , ping_check_timeout_ms
    , ping_check_retries
    , domain_name
    , dns_updates
    , dns_overwrite_for_dynamic_lease
    , dns_ttl
    , server_address
    , server_host_name
    , boot_file_name
    , router_address
    , use_this_dns_server
    , allow_only_reserved_leases
    , block_locally_administered_mac_addresses
    , ignore_client_identifier_option
)
VALUES (
    $name
    , $enabled
    , $startingAddress
    , $endingAddress
    , $subnetMask
    , $leaseTimeDays
    , $leaseTimeHours
    , $leaseTimeMinutes
    , $offerDelayMs
    , $pingCheckEnabled
    , $pingCheckTimeoutMs
    , $pingCheckRetries
    , $domainName
    , $dnsUpdates
    , $dnsOverwriteForDynamicLease
    , $dnsTtl
    , $serverAddress
    , $serverHostName
    , $bootFileName
    , $routerAddress
    , $useThisDnsServer
    , $allowOnlyReservedLeases
    , $blockLocallyAdministeredMacAddresses
    , $ignoreClientIdentifierOption
)
RETURNING id
