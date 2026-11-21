INSERT INTO device_addresses (device_id, position, address)
SELECT $deviceId, key, ip_bytes(value)
FROM json_each($addresses)
