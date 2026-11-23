INSERT INTO blocking_device_pauses (device_id, until)
VALUES ($deviceId, $until)
ON CONFLICT (device_id) DO UPDATE SET until = excluded.until
