-- Users, groups, grants, sessions, tokens, and the sign-in settings. Times are Unix milliseconds UTC. The auth manager
-- keeps all of it in memory and writes it whole in one transaction, so the auth_settings row is there exactly when
-- the rest is. Sections and flags are the server's PermissionSection and PermissionFlag values.

-- The idle timeout and the OIDC settings. One row. The client secret is kept as given, since the server sends it to
-- the identity provider.
CREATE TABLE auth_settings (
    id INTEGER PRIMARY KEY CHECK (id = 1)
    , idle_timeout_seconds INTEGER NOT NULL
    , sso_enabled INTEGER NOT NULL CHECK (sso_enabled IN (0, 1))
    , sso_authority TEXT
    , sso_client_id TEXT
    , sso_client_secret TEXT
    , sso_metadata_address TEXT
    , sso_allow_signup INTEGER NOT NULL CHECK (sso_allow_signup IN (0, 1))
    , sso_allow_signup_only_for_mapped_users INTEGER NOT NULL CHECK (sso_allow_signup_only_for_mapped_users IN (0, 1))
) STRICT;

CREATE TABLE auth_sso_scopes (
    scope TEXT NOT NULL PRIMARY KEY
) STRICT;

-- Identity provider groups and the local group each one maps to, by name.
CREATE TABLE auth_sso_group_map (
    remote_group TEXT NOT NULL PRIMARY KEY
    , local_group TEXT NOT NULL
) STRICT;

CREATE TABLE auth_groups (
    name TEXT NOT NULL PRIMARY KEY
    , description TEXT NOT NULL
) STRICT;

-- A local user's password is a PBKDF2-SHA256 hash with its salt and iterations (password_hash_type 2), or
-- upstream's older HMAC-SHA256 hash (1). SSO users have an identifier and no password. totp_key_uri holds the TOTP
-- secret as an otpauth URI, since checking a code needs the secret itself.
CREATE TABLE auth_users (
    username TEXT NOT NULL PRIMARY KEY
    , display_name TEXT NOT NULL
    , type INTEGER NOT NULL
    , sso_identifier TEXT
    , password_hash_type INTEGER NOT NULL
    , password_iterations INTEGER NOT NULL
    , password_salt BLOB
    , password_hash TEXT
    , totp_key_uri TEXT
    , totp_enabled INTEGER NOT NULL CHECK (totp_enabled IN (0, 1))
    , disabled INTEGER NOT NULL CHECK (disabled IN (0, 1))
    , session_timeout_seconds INTEGER NOT NULL
    , previous_sign_in_at INTEGER NOT NULL
    , previous_sign_in_address BLOB NOT NULL
    , recent_sign_in_at INTEGER NOT NULL
    , recent_sign_in_address BLOB NOT NULL
) STRICT;

CREATE TABLE auth_group_members (
    username TEXT NOT NULL REFERENCES auth_users (username) ON DELETE CASCADE
    , group_name TEXT NOT NULL REFERENCES auth_groups (name) ON DELETE CASCADE
    , PRIMARY KEY (username, group_name)
) STRICT;

CREATE INDEX auth_group_members_group_name ON auth_group_members (group_name);

-- The sections that have grants, each section's grants, its items (zones, by lowercase name), and each item's grants.
CREATE TABLE auth_sections (
    section INTEGER NOT NULL PRIMARY KEY
) STRICT;

CREATE TABLE auth_section_user_grants (
    section INTEGER NOT NULL REFERENCES auth_sections (section) ON DELETE CASCADE
    , username TEXT NOT NULL REFERENCES auth_users (username) ON DELETE CASCADE
    , flags INTEGER NOT NULL
    , PRIMARY KEY (section, username)
) STRICT;

CREATE INDEX auth_section_user_grants_username ON auth_section_user_grants (username);

CREATE TABLE auth_section_group_grants (
    section INTEGER NOT NULL REFERENCES auth_sections (section) ON DELETE CASCADE
    , group_name TEXT NOT NULL REFERENCES auth_groups (name) ON DELETE CASCADE
    , flags INTEGER NOT NULL
    , PRIMARY KEY (section, group_name)
) STRICT;

CREATE INDEX auth_section_group_grants_group_name ON auth_section_group_grants (group_name);

CREATE TABLE auth_section_items (
    section INTEGER NOT NULL REFERENCES auth_sections (section) ON DELETE CASCADE
    , item TEXT NOT NULL
    , PRIMARY KEY (section, item)
) STRICT;

CREATE TABLE auth_item_user_grants (
    section INTEGER NOT NULL
    , item TEXT NOT NULL
    , username TEXT NOT NULL REFERENCES auth_users (username) ON DELETE CASCADE
    , flags INTEGER NOT NULL
    , PRIMARY KEY (section, item, username)
    , FOREIGN KEY (section, item) REFERENCES auth_section_items (section, item) ON DELETE CASCADE
) STRICT;

CREATE INDEX auth_item_user_grants_username ON auth_item_user_grants (username);

CREATE TABLE auth_item_group_grants (
    section INTEGER NOT NULL
    , item TEXT NOT NULL
    , group_name TEXT NOT NULL REFERENCES auth_groups (name) ON DELETE CASCADE
    , flags INTEGER NOT NULL
    , PRIMARY KEY (section, item, group_name)
    , FOREIGN KEY (section, item) REFERENCES auth_section_items (section, item) ON DELETE CASCADE
) STRICT;

CREATE INDEX auth_item_group_grants_group_name ON auth_item_group_grants (group_name);

-- Sessions and tokens. token is the SHA-256 hash of the secret for console sessions (type 8) and /api/v1 tokens
-- (16), and the token itself for the old API's sessions and tokens (1, 2), as upstream keeps them. created_at is set
-- for console sessions and /api/v1 tokens, sign_in_method for console sessions, and expires_at for /api/v1 tokens
-- that expire.
CREATE TABLE auth_sessions (
    token TEXT NOT NULL PRIMARY KEY
    , type INTEGER NOT NULL
    , name TEXT
    , username TEXT NOT NULL REFERENCES auth_users (username) ON DELETE CASCADE
    , last_seen_at INTEGER NOT NULL
    , last_seen_address BLOB NOT NULL
    , last_seen_user_agent TEXT
    , created_at INTEGER
    , sign_in_method INTEGER NOT NULL
    , expires_at INTEGER
) STRICT;

CREATE INDEX auth_sessions_username ON auth_sessions (username);

-- An /api/v1 token's own permission set.
CREATE TABLE auth_token_permissions (
    token TEXT NOT NULL REFERENCES auth_sessions (token) ON DELETE CASCADE
    , section INTEGER NOT NULL
    , flags INTEGER NOT NULL
    , PRIMARY KEY (token, section)
) STRICT;
