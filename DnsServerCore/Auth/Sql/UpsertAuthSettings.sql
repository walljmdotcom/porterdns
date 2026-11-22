INSERT INTO auth_settings (
    id
    , idle_timeout_seconds
    , sso_enabled
    , sso_authority
    , sso_client_id
    , sso_client_secret
    , sso_metadata_address
    , sso_allow_signup
    , sso_allow_signup_only_for_mapped_users
)
VALUES (
    1
    , $idleTimeoutSeconds
    , $ssoEnabled
    , $ssoAuthority
    , $ssoClientId
    , $ssoClientSecret
    , $ssoMetadataAddress
    , $ssoAllowSignup
    , $ssoAllowSignupOnlyForMappedUsers
)
ON CONFLICT (id) DO UPDATE SET
    idle_timeout_seconds = excluded.idle_timeout_seconds
    , sso_enabled = excluded.sso_enabled
    , sso_authority = excluded.sso_authority
    , sso_client_id = excluded.sso_client_id
    , sso_client_secret = excluded.sso_client_secret
    , sso_metadata_address = excluded.sso_metadata_address
    , sso_allow_signup = excluded.sso_allow_signup
    , sso_allow_signup_only_for_mapped_users = excluded.sso_allow_signup_only_for_mapped_users
