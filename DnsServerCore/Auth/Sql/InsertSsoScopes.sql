INSERT INTO auth_sso_scopes (scope)
SELECT value
FROM json_each($scopes)
