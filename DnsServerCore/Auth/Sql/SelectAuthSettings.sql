SELECT
    idle_timeout_seconds
    , sso_enabled
    , sso_authority
    , sso_client_id
    , sso_client_secret
    , sso_metadata_address
    , sso_allow_signup
    , sso_allow_signup_only_for_mapped_users
FROM auth_settings
WHERE id = 1
