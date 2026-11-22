INSERT INTO auth_sessions (
    token
    , type
    , name
    , username
    , last_seen_at
    , last_seen_address
    , last_seen_user_agent
    , created_at
    , sign_in_method
    , expires_at
)
VALUES (
    $token
    , $type
    , $name
    , $username
    , $lastSeenAt
    , $lastSeenAddress
    , $lastSeenUserAgent
    , $createdAt
    , $signInMethod
    , $expiresAt
)
