SELECT rule_id, protocol, address, dnssec_validation
FROM forwarding_rule_forwarders
ORDER BY rule_id, position
