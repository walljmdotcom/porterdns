INSERT INTO devices (
    id
    , mac
    , console_name
    , dhcp_name
    , reverse_dns_name
    , reverse_dns_address
    , reverse_dns_checked_at
    , first_seen_at
    , last_seen_at
)
VALUES (
    $id
    , $mac
    , $consoleName
    , $dhcpName
    , $reverseDnsName
    , $reverseDnsAddress
    , $reverseDnsCheckedAt
    , $firstSeenAt
    , $lastSeenAt
)
ON CONFLICT (id) DO UPDATE SET
    console_name = excluded.console_name
    , dhcp_name = excluded.dhcp_name
    , reverse_dns_name = excluded.reverse_dns_name
    , reverse_dns_address = excluded.reverse_dns_address
    , reverse_dns_checked_at = excluded.reverse_dns_checked_at
    , first_seen_at = excluded.first_seen_at
    , last_seen_at = excluded.last_seen_at
