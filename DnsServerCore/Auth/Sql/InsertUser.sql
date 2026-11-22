INSERT INTO auth_users (
    username
    , display_name
    , type
    , sso_identifier
    , password_hash_type
    , password_iterations
    , password_salt
    , password_hash
    , totp_key_uri
    , totp_enabled
    , disabled
    , session_timeout_seconds
    , previous_sign_in_at
    , previous_sign_in_address
    , recent_sign_in_at
    , recent_sign_in_address
)
VALUES (
    $username
    , $displayName
    , $type
    , $ssoIdentifier
    , $passwordHashType
    , $passwordIterations
    , $passwordSalt
    , $passwordHash
    , $totpKeyUri
    , $totpEnabled
    , $disabled
    , $sessionTimeoutSeconds
    , $previousSignInAt
    , $previousSignInAddress
    , $recentSignInAt
    , $recentSignInAddress
)
