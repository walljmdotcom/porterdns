INSERT INTO auth_group_members (username, group_name)
SELECT $username, value
FROM json_each($groupNames)
