INSERT INTO queries (
    id, at, device_id, client, client_hash, name, reversed_name, type, result, rcode, protocol, duration_us, answer
    , blocked_source, blocked_list_id, blocked_rule_id, blocked_rule, via
)
VALUES (
    $id, $at, $deviceId, $client, $clientHash, $name, $reversedName, $type, $result, $rcode, $protocol, $durationUs
    , $answer, $blockedSource, $blockedListId, $blockedRuleId, $blockedRule, $via
)
