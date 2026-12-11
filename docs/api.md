# HTTP API

The design for PorterDNS's HTTP API, the server's only API and the one the web UI calls. The web UI follows the mockup in [mockups/console/](../mockups/console/). Phase 4 built the foundation and the pages the engine already supported, and later phases added the endpoints marked for them. Paths in the endpoint tables are relative to `/api/v1`.

## Contents

- [Settled decisions](#settled-decisions)
- [Conventions](#conventions)
- [Auth and sessions](#auth-and-sessions)
- [Live stream](#live-stream)
- [Endpoints](#endpoints)
  - [Sign-in and account](#sign-in-and-account)
  - [Tokens and sessions](#tokens-and-sessions)
  - [Users and permissions](#users-and-permissions)
  - [System and server log](#system-and-server-log)
  - [Metrics](#metrics)
  - [Devices](#devices)
  - [DHCP](#dhcp)
  - [Blocking](#blocking)
  - [Query log](#query-log)
  - [Statistics](#statistics)
  - [Zones](#zones)
  - [Look up and cache](#look-up-and-cache)
  - [Settings](#settings)
- [Pages](#pages)
- [Mockup and plan differences](#mockup-and-plan-differences)

## Settled decisions

Boss settled these. The rest of the doc follows them.

1. **Access.** Upstream's per-section permissions stay: users and groups get view, modify, and delete per section, zones also take per-zone grants, and a token carries its own permission set, never more than its maker's current permissions.
2. **Rule precedence.** The most specific scope wins (device over group over everyone), and allow wins a tie at one scope.
3. **Query log domain filter.** A filter matches the name and its subdomains through an index, with no substring matching.
4. **Undo.** The web UI undoes by sending the inverse call. Zone delete and lease release get a confirm step instead, and so do the destructive actions listed under [Undo](#undo).
5. **Session cookie.** Always `Secure`, so the web UI must be served over HTTPS (Porter's TLS or a reverse proxy), `localhost` excepted.
6. **Metrics.** They move to `/api/v1/metrics` with upstream's names and format.
7. **Device vendor.** Porter bundles the IEEE registries, and a randomized MAC shows as a private address.

## Conventions

### Prefix and versioning

- Everything lives under `/api/v1/`.
- The web UI is served at `/`, on every path outside `/api` and `/sso`. Paths in `/assets/` are files, and a missing one is a 404. Any other `GET` gets the web UI's page, whose router reads the path, so `/zones/core.home` can be bookmarked. Web UI responses carry a Content-Security-Policy that allows only the web UI's own origin and no inline script or style, keeping the configured `frame-ancestors`. They also send `Cache-Control: no-cache`, `X-Content-Type-Options: nosniff`, `Referrer-Policy: same-origin`, `X-Robots-Tag: noindex, nofollow`, and, when `frame-ancestors` is `'none'`, `X-Frame-Options: DENY`.
- v1 changes only by addition: new endpoints, new optional request fields, new response fields, new enum values. The web UI treats an unknown enum value as "other". A breaking change goes to `/api/v2/`, with v1 kept until nothing calls it.
- Once v1 ships, each change to it gets a line in a Changelog section at the end of this file.

### Resources and identifiers

- Paths are plural nouns in kebab-case, nested only where the child can't exist without its parent: records in a zone, reservations in a scope, keys in a zone's DNSSEC. An action that isn't create, read, update, or delete is a `POST` to a verb under the resource (`/zones/{name}/resync`).
- `GET` reads and never changes state. `POST` creates or acts. `PUT` replaces a whole resource or settings section. `PATCH` takes a JSON merge patch (RFC 7396): an absent field is left alone, `null` clears it. `DELETE` removes.
- Things Porter creates (devices, lists, groups, rules, tokens, sessions) get server-assigned opaque string IDs. Things the engine already keys by name keep the name: zones, DHCP scopes, leases and reservations by MAC within a scope, and log files by date.
- A device ID is not its MAC. Devices seen only by IP have no MAC, and phones rotate theirs.
- Zone records have no ID in the engine. The API gives each record an opaque `id` encoding its name, type, and data. Editing a record returns its new `id`.
- Responses are API models, mapped from engine objects and database rows, never the rows themselves. Filter names describe the domain (`device`, `result`), not columns (`client_ip`, `response_type`).

### Undo

The web UI undoes an action by sending its inverse: a delete for a create, a create with the old body for a delete, the old values for a change. Rules, lists, groups, device moves, and pauses can be rebuilt that way, so their `GET` bodies carry everything the create needs. Zone delete and lease release can't, so the web UI asks to confirm them and shows no Undo. Boss also settled that destructive actions confirm even where an inverse exists: on the Zones page that covers deleting a record or a DNSSEC key, retiring a key, unsigning, converting a zone, replacing its zone file, and importing with `overwrite`; on the DHCP page it covers deleting a scope, with no Undo. The last two Zones actions still offer Undo, which puts the old file back, in an unsigned zone. The server keeps no deleted copies.

### JSON

- Field names are camelCase. Bodies are `application/json; charset=utf-8`, except uploads (multipart) and downloads (zone files, CSV, logs, backups).
- Timestamps are RFC 3339 in UTC with millisecond precision: `2026-11-19T14:02:11.204Z`. The web UI formats local time. A date with no time is `yyyy-MM-dd`.
- "Today" is the server's day everywhere: from midnight to midnight in the server's time zone, so a day is 23 or 25 hours across a daylight-saving change. The server works out every day boundary and says the date (`/system`'s `today`, a day bucket's `date`), since a browser in another zone, or one guessing the server's, would put the midnights elsewhere. `queriesToday`, `blockedToday`, `hitsToday`, `/stats?days=`, and the `1d` bucket all follow it.
- Durations are integer seconds with a `Seconds` suffix (`leaseSeconds`). DNS `ttl` fields are seconds by convention and keep the bare name. Latencies are integer milliseconds with an `Ms` suffix (`durationMs`).
- Enums are lowerCamel strings (`blocked`, `nxDomain`, `https`). DNS record types and classes keep their mnemonics (`A`, `AAAA`, `HTTPS`, `IN`), and a type without one is `TYPE65280` as in RFC 3597.
- Every response field is always present. `null` means no value; no field is left out to mean null.
- Addresses and networks are strings (`192.168.1.0/24`). MACs are uppercase and colon-separated. Domain names are lowercase, without the trailing dot, in punycode.
- A name server address is a host name or IP with an optional port, or a DoH URL, optionally followed by an IP in parentheses: `dns.quad9.net:853 (9.9.9.9)`, `https://cloudflare-dns.com/dns-query (1.1.1.1)`. IPv6 with a port goes in brackets. This is the engine's existing format.
- Secrets (the OIDC client secret, TSIG secrets, certificate and proxy passwords) are write-only. A `GET` returns `…Set: true` or `false` in place of the value. A `PUT` with the secret field absent keeps the stored one; a string replaces it.

### Errors

Every error uses one format, RFC 9457 problem details, as `application/problem+json`:

```json
{
  "status": 422,
  "code": "validation-failed",
  "title": "Some fields are invalid.",
  "detail": null,
  "errors": { "lastAddress": ["Must come after the first address."] }
}
```

`code` is the stable, machine-readable part; `title` and `detail` are for people. `errors` maps request fields to messages and is `null` when no field is at fault. Some codes add fields, named in the endpoint that returns them. No response carries a stack trace or an engine exception message; a 500 says when it happened so the server log line can be found.

| Status | Codes |
|---|---|
| 400 | `bad-request` (malformed JSON or parameters) |
| 401 | `unauthenticated`, `invalid-credentials`, `totp-required` |
| 403 | `forbidden` (a permission is missing; adds `required { section, flag, zone }`, with `zone` null outside zone grants, and `required` itself null when an API token calls an endpoint only a web UI session may), `csrf-rejected`, `account-disabled` |
| 404 | `not-found` |
| 409 | `conflict` (already exists, the resource changed since it was read, or its state doesn't allow the action, such as resyncing a primary zone), `port-in-use` |
| 413 | `too-large` |
| 415 | `unsupported-media-type` |
| 422 | `validation-failed` |
| 429 | `locked-out` (adds `retryAfterSeconds`) |
| 500 | `internal` (adds `at`, the time to look for in the server log) |
| 502 | `lookup-failed` (the DNS server a lookup asked timed out, refused the connection, failed TLS, or sent no DNS message) |
| 503 | `unavailable` (Keycloak unreachable, or the feature is turned off, such as query history) |

### Pagination and filtering

- Small collections return everything as `{ "items": [...] }`: zones, devices, groups, lists, DHCP scopes and leases, tokens, sessions, log files.
- Collections that grow without bound use keyset pagination: the query log, rules, a zone's records, cache children, and server log lines. Requests take `limit` (default 100, at most 1000) and `cursor` (opaque, from the previous page). Responses are `{ "items": [...], "nextCursor": "…" }`, with `nextCursor` null on the last page. There are no offsets, and list responses carry no totals; a page that shows a count gets it from a separate endpoint.
- The query log pages newest first by entry ID, which rises with time. Each filter column gets an index ending in the entry ID, so a filtered page is an index range scan.
- Filters are query parameters. Repeating one ORs its values (`result=blocked&result=cached`); different parameters AND. Time ranges are `from` (inclusive) and `to` (exclusive).
- The web UI keeps filter state in its own URL and passes it straight through to these parameters, so a bookmarked page is one API call.

## Auth and sessions

### Permissions

The API keeps upstream's permission model and the engine's `Auth/` code behind it.

- A user is local (password and optional TOTP) or from Keycloak. The local admin is a local user in Administrators, kept for when Keycloak is down.
- Users belong to groups. Upstream's four built-in groups stay: Administrators, DNS Administrators, DHCP Administrators, and Everyone, which every user joins. Built-in groups can't be renamed or deleted.
- A grant gives a user or a group any of three flags on a section: `view`, `modify`, and `delete`. A user holds every flag granted to them or to any of their groups.
- A Keycloak user's groups come from the sign-in settings' group map, which maps Keycloak groups to local groups and is applied at each sign-in.
- Zones also take grants per zone. Listing zones needs `zones: view` and returns only the zones the caller can view. Creating one needs `zones: modify` and grants all three flags on the new zone to its creator, Administrators, and DNS Administrators, as upstream does; a clone also takes its source zone's grants. Every other zone endpoint checks the caller's grant on that zone, after the section flag. A zone that doesn't exist answers 403 like one the caller has no grant on, for an administrator too, so a zone's name doesn't leak.

| Section | Covers | Phase |
|---|---|---|
| `administration` | `/users`, `/groups`, `/permissions`, `/settings/sign-in`, and other people's tokens and sessions | 4 |
| `blocking` | `/blocking`, and a device's group and pause | 6, replacing upstream's Allowed and Blocked sections |
| `cache` | `/cache` | 4 |
| `dashboard` | `/stats`, `/metrics` | 4 |
| `devices` | `/devices` except group and pause, `/vendor-registry` | 5 |
| `dhcp` | `/dhcp` (upstream's DhcpServer section) | 5 |
| `dnsClient` | `/lookup` | 4 |
| `logs` | `/logs`, `/queries` | 4 |
| `settings` | `/settings` except sign-in, and `/backup`, whose parts also need their own sections' flags (see [Settings](#settings)) | 4 |
| `zones` | `/zones`, with per-zone grants | 4 |

An endpoint needs one flag on its section: `view` for `GET`, `modify` for `POST`, `PUT`, and `PATCH`, and `delete` for `DELETE`. Each endpoint group names its section, and a row names its flag only where it breaks that rule. `/auth`, `/me`, `/system`, `/events` (whose topics check their own sections), and your own tokens and sessions need only a session. In the code, every endpoint names its section (`RequireSection` or `RequirePermission`), allows anonymous calls, or is marked `AllowAnySignedInCaller` with its handler doing the checking. `PermissionFilterTests` fails on one that does none of these. A new section starts with grants to Administrators only, except that phase 6 grants `blocking` to whoever holds Blocked.

### Web UI sessions

- Sessions live on the server. Sign-in sets one cookie, `__Host-porter-session`, holding a random 256-bit ID, with `HttpOnly; Secure; SameSite=Lax; Path=/`. The server stores a SHA-256 hash of the ID with the user, sign-in method, created and last-seen times, address, and user agent. Permissions are read from the user at each request, not stored in the session, so a change takes effect at once. No token reaches page JavaScript. Keycloak's tokens are used once to read the user's claims and then dropped.
- The cookie is always `Secure`, so the web UI must be served over HTTPS, by Porter's own TLS or a reverse proxy. Over plain HTTP the browser drops the cookie and sign-in fails. `localhost` is the exception, since browsers treat it as secure.
- One idle timeout applies to everyone (sign-in settings): 30 minutes by default, from 1 minute to 7 days. Every request except the live stream resets it, so an open tab still times out.
- Sign-in always issues a new ID. Sign-out deletes the server record and clears the cookie. Sessions survive restarts, as they do today.
- The cookie is `Lax`, not `Strict`, because Keycloak returns the user with a cross-site form POST to `/sso/callback`. A `Strict` cookie set there isn't sent on the redirect that follows, so the first web UI load would look signed out.

### CSRF

- Every `POST`, `PUT`, `PATCH`, and `DELETE` not carrying an API token must carry an `Origin` header that matches the web UI's own origin, after trusted-proxy headers. Anything else gets 403 `csrf-rejected`. That includes requests with no session, so a page on another host can't sign the browser in to its own account either.
- `SameSite=Lax` already keeps the cookie off cross-site POSTs, but `home` isn't a public suffix, so every `*.home` host counts as same-site to the web UI. The Origin check is what stops a page on another home host.
- JSON endpoints accept only `application/json`, which a cross-site form can't send, and the API answers no CORS preflight. Upload endpoints rely on the Origin check alone.
- Requests carrying an API token skip the check, since a header isn't sent by the browser on its own. `GET`s change nothing and need no check.

### API tokens

- A token is made in the web UI with a name, its own permission set, and an optional expiry. The set has the same shape as `/me`'s `permissions` and, when the token is made, can't hold a flag its maker lacks. It's shown once, as `pt_` followed by 32 random bytes in base32, and stored as a SHA-256 hash.
- Its maker, or anyone with `administration: modify`, can later change its name, permission set, and expiry. An edit can add only flags the editor holds, and can keep flags the token already holds. The secret never changes and isn't shown again. The token's next request holds the new set, and a stream it has open checks the new set at its next event.
- Clients send `Authorization: Bearer pt_…`. Tokens are never accepted in a query string or a cookie. When a request has both a cookie and a token, the token wins.
- At each use a token holds only the flags that both it and its maker hold right then. Lowering the maker's permissions narrows every token they made, and a disabled or deleted maker's tokens stop working. An admin's edit can give a token a flag its maker lacks, and the token can't use it until the maker holds it too. A token carries no per-zone grants; zone endpoints check its maker's.
- A token can't change who has access: it can't create or edit tokens, write to `/users`, `/groups`, `/permissions`, `/zones/{name}/permissions`, or `/me`, change sign-in settings, or sign out. Those answer 403 `forbidden` with `required: null`. `GET /me` with a token reports the flags the token holds right then.
- Each use records the time and address at most once a minute per token, saved to `porter.db` with auth's next write.

### Sign-in flow

```mermaid
sequenceDiagram
    participant B as Browser
    participant P as Porter
    participant K as Keycloak
    B->>P: GET /api/v1/auth/oidc/start?return=/
    P-->>B: 302 to Keycloak
    B->>K: sign in
    K-->>B: form POST to /sso/callback
    B->>P: POST /sso/callback (code)
    P->>K: exchange code, read claims
    P-->>B: Set-Cookie session, 302 to /
    B->>P: GET /api/v1/me
```

`/sso/callback` keeps its path because Keycloak has it registered. A failed sign-in goes to `/#error=` followed by the message.

Local users, the local admin among them, sign in with `POST /auth/local`. Five failures from one address (one /64 for IPv6) lock it out for five minutes, as the engine does today.

A TOTP code works once, and only within one 30-second step of now; once a code is used, a code from an earlier step is refused too. When sign-up is limited to mapped users, a returning Keycloak user in no mapped group is refused, as a new one is.

## Live stream

The live query feed and server-side notices use Server-Sent Events at `GET /api/v1/events`. WebSocket was the alternative; SSE wins because:

- The traffic is one way, server to browser. Actions already go through ordinary requests.
- It's plain HTTP, so the session cookie, access check, and trusted-proxy handling apply unchanged, and Caddy passes it without upgrade settings.
- `EventSource` reconnects on its own and sends `Last-Event-ID`, which maps onto the query log's keyset cursor, so a reconnect replays what it missed.
- Neither end needs a library.

The cost: over HTTP/1.1 a browser opens at most six connections per host, so the web UI opens one stream per tab and changes its parameters by reconnecting. HTTP/2 over HTTPS removes the limit.

Parameters: `topics` (comma-separated: `queries`, `notices`, `pause`; default `notices`) and, for `queries`, the same filters as `GET /queries`, applied on the server. `queries` needs `logs: view` and `pause` needs `blocking: view`; asking for a topic without its flag gets 403 `forbidden`, and an unknown topic 400 `bad-request`. The `queries` filters leave out `from` and `to`. A stream holds 1,000 events for a client that isn't reading, then drops what follows and sends one `gap`. A `notice` reaches only callers with `view` on the section it concerns, checked when it is sent. A token may open a stream too, and its stream closes when the token is revoked. The stream starts with a `: connected` comment once the server is listening for events.

| Event | `id` | Data | Phase |
|---|---|---|---|
| `query` | query log entry ID | Same object as a `GET /queries` item | 7 |
| `notice` | none | `{ level (info, warning, error), message, link }`. Server-side happenings: a list update finished or failed, a forwarder went down or came back, a scope failed to start, a restore was staged and the server is restarting. | 4, with sources added by later phases |
| `pause` | none | Same body as `GET /blocking/pause`, sent when any tab or device changes it | 6 |
| `gap` | none | `{ since }`. The server dropped events for this client; the web UI refetches. | 7 |

A comment line every 15 seconds keeps proxies from closing the stream. Each connection buffers at most 1000 events; past that the server drops events and sends `gap`. A reconnect that sends `Last-Event-ID` gets the queries its filter matches that are newer than that id, oldest first, at most 1000, with a `gap` first when it missed more. Toasts that confirm the user's own action come from that action's response, not the stream. The server closes a stream when its session ends; the web UI then calls `GET /me` and goes to sign-in on 401.

## Endpoints

**Phase** is the build phase that added the endpoint, as are the phase numbers elsewhere in this doc; PLAN.md no longer lists the phases. **Engine** says what the engine did when the phase began: `today` means the phase only wrote the endpoint, `partial` names what was missing, and `new` means the phase built the engine feature too.

### Sign-in and account

These need only a session, or no auth where marked.

| Method | Path | Purpose and notable fields | Phase | Engine |
|---|---|---|---|---|
| GET | `/auth/methods` | No auth. `{ oidc: { enabled, label }, local }` for the login page. `label` is always `Keycloak`, since the server keeps no name for its provider. `local` is true while any local user is enabled. | 4 | today |
| GET | `/auth/oidc/start` | No auth. `return`, a web UI path (default `/`): it starts with `/`, lies outside `/api` and `/sso`, and holds no `//`, backslash, control character, `%`, or `.` or `..` segment. Anything else, or a second `return`, is 400 `bad-request`. 302 to Keycloak; 503 `unavailable` when Keycloak can't be reached or single sign-on is off. | 4 | today |
| POST | `/sso/callback` | Outside `/api/v1`: the OIDC handler. Sets the user's groups from the group map, creates the session, sets the cookie, 302 to `return`. | 4 | partial: handed the token to page JavaScript |
| POST | `/auth/local` | No auth. `{ username, password, totp }` for any local user. 204 with the cookie. 401 `totp-required` when the user has 2FA and `totp` is null, so the login page asks for the code and sends all three again. 401 `invalid-credentials` (wrong password or code) adds `attemptsLeft`; 403 `account-disabled` with the right password; 429 `locked-out`. | 4 | today |
| POST | `/auth/sign-out` | Deletes the current session, clears the cookie. | 4 | today |
| GET | `/me` | `username, displayName, type (local, keycloak), groups, permissions, totpEnabled, idleTimeoutSeconds`. `permissions` maps every section to `{ view, modify, delete }`, so the web UI shows only what the user can use; `devices` joined in phase 5 and `blocking` in phase 6. | 4 | today |
| PUT | `/me/password` | Local users; 422 for a Keycloak user. `{ currentPassword, newPassword }`, with no TOTP code. Signs out your other sessions; your tokens keep working. A wrong current password is 401 `invalid-credentials` and counts toward the lockout. | 4 | today |
| POST | `/me/totp` | Local users; 422 for a Keycloak user. Starts 2FA setup or a reset: returns `{ secret, uri }`, the new secret and its `otpauth://` URI. The old secret works until confirmed. | 4 | today |
| POST | `/me/totp/confirm` | `{ code }` from the new secret turns 2FA on with it, and the code counts as used. 422 `validation-failed` for a wrong code; 409 `conflict` when no setup was started. | 4 | today |
| DELETE | `/me/totp` | Local users. Turns 2FA off and drops any setup in progress. | 4 | today |

### Tokens and sessions

| Method | Path | Purpose and notable fields | Phase | Engine |
|---|---|---|---|---|
| GET | `/tokens` | Your tokens, or everyone's with `administration: view`. `id, name, createdBy, permissions, createdAt, expiresAt, lastUsedAt, lastUsedFrom`. | 4 | today |
| POST | `/tokens` | `{ name, permissions, expiresAt }`. 422 `validation-failed` when `permissions` holds a flag you lack or names an unknown section, with the error under `permissions.{section}`, or when `expiresAt` isn't in the future. 201 with the token record plus `token`, shown once. Only from a session, not a token. | 4 | today |
| PATCH | `/tokens/{id}` | `{ name, permissions, expiresAt }`, a merge patch: a section left out of `permissions` keeps its flags, a null section loses them, and within a section a flag left out keeps its value. `expiresAt: null` makes the token never expire; `name` and `permissions` can't be null. Every field is checked before any is applied, with the same 422s as POST, except that `permissions` may keep a flag you lack when the token already holds it. 200 with the token record, without `token`; the secret doesn't change. Your own with a session alone, anyone's with `administration: modify`; any other ID, or a revoked or expired token, is 404. Only from a session, not a token. | 4 | today |
| DELETE | `/tokens/{id}` | Revoke; takes effect on the next request. Your own with a session or token alone, anyone's with `administration: delete`; any other ID is 404. | 4 | today |
| GET | `/sessions` | Web UI sessions: your own, or everyone's with `administration: view`. `id, user, method (keycloak, local), createdAt, lastSeenAt, address, userAgent, current`. | 4 | today |
| DELETE | `/sessions/{id}` | Sign a session out and close its streams. Your own with a session alone, anyone's with `administration: delete`; any other ID is 404. Signing out the current session also clears its cookie. | 4 | today |

The System page's session table also shows token use. The web UI merges `/tokens` rows into it by `lastUsedAt`.

### Users and permissions

Section: `administration`. No mockup page calls these; the web UI's Users and permissions page does. Every POST, PATCH, and DELETE here needs `administration: delete`, the same flag as changing grants. Creating a user, setting a password, or changing group members confers access, so `modify` alone would let a caller add themselves to Administrators.

| Method | Path | Purpose and notable fields | Phase | Engine |
|---|---|---|---|---|
| GET | `/users` | `username, displayName, type (local, keycloak), disabled, totpEnabled, groups, lastSignInAt, lastSignInFrom`. | 4 | today |
| POST | `/users` | `{ username, displayName, password, groups }`. Creates a local user, who also joins Everyone. 201 with the user's full record; 409 `conflict` when the name is taken. Keycloak users are created at their first sign-in. | 4 | today |
| GET | `/users/{username}` | Same fields plus `permissions`, the flags the user holds on each section through their own grants and their groups'. | 4 | today |
| PATCH | `/users/{username}` | `{ username, displayName, disabled, groups, password, totpEnabled }`. Every field is checked before any is applied. `totpEnabled` can only turn 2FA off. For a Keycloak user, Keycloak owns the name, display name, password, and 2FA, and the group map owns their groups while one is set, so changing those is a 422. A new `password` ends the user's web UI sessions, as for a compromised account, and keeps their API tokens and the caller's own session. `disabled: true` ends the user's sessions and stops their tokens until re-enabled; disabling your own account is 409 `conflict`. Everyone stays in `groups`, and so does Administrators when you change your own. Renaming a user whose password is in upstream's old hash scheme needs a new `password` in the same patch. | 4 | today |
| DELETE | `/users/{username}` | Deletes the user with their sessions, tokens, and grants. 409 `conflict` for your own account. | 4 | today |
| GET | `/groups` | `name, description, memberCount, builtIn`. | 4 | today |
| POST | `/groups` | `{ name, description }`. | 4 | today |
| GET | `/groups/{name}` | Same fields plus `members`. | 4 | today |
| PATCH | `/groups/{name}` | `{ name, description, members }`. `members` are usernames. 409 `conflict` when renaming a built-in group or changing Everyone's members. Setting Administrators' members keeps you in it. Adding a Keycloak user while the sign-in group map is set is a 422. | 4 | today |
| DELETE | `/groups/{name}` | Removes the group from its members and drops its grants. 409 `conflict` for a built-in group. | 4 | today |
| GET | `/permissions` | `{ items }`, one per section: `section, users [{ username, view, modify, delete }], groups [{ name, view, modify, delete }]`. | 4 | today |
| PUT | `/permissions/{section}` | `{ users, groups }`, replacing the section's grants; an unknown user or group is a 422, and an unknown section 404. Administrators always keep all three flags, as do DNS Administrators on `zones` and DHCP Administrators on `dhcp`, whatever the body says. `administration: delete`. | 4 | today |
| GET | `/zones/{name}/permissions` | The zone's grants, in the same shape with `section: "zones"`. `zones: modify` and `view` on the zone, not `administration`. A missing zone grant is 403 with `required.zone` set, for a zone that doesn't exist too. | 4 | today |
| PUT | `/zones/{name}/permissions` | Replace the zone's grants, keeping Administrators and DNS Administrators full as above. `zones: modify` and `delete` on the zone, not `administration`. | 4 | today |

There is no per-user session timeout, which upstream has; one idle timeout in the sign-in settings covers everyone.

### System and server log

Section: `logs`, except `/system`, which any caller may read, from a session or a token.

| Method | Path | Purpose and notable fields | Phase | Engine |
|---|---|---|---|---|
| GET | `/system` | `serverName, version, commit, upstreamVersion, securityCheckedThrough, runtime, os, architecture, container, startedAt, configFolder, today`. For the rail footer, About, and the server log's "Today". `today` is the server's date. `version` is Porter's own; `commit` is null for a build made outside a git checkout; `container` is true in Microsoft's .NET container images, which set `DOTNET_RUNNING_IN_CONTAINER`. | 4 | today, with versions from build metadata in DnsServerCore.csproj |
| GET | `/logs` | Log files, newest first: `date, sizeBytes`. Only files named by a date are listed. | 4 | today |
| GET | `/logs/{date}` | Keyset-paged entries in file order: `{ items: [{ at, text }], nextCursor }`. An entry is a timestamped line plus the lines after it that have no timestamp, such as a stack trace, joined with `\n`; `at` is null for lines at the top of a file that no timestamp leads. With no cursor it returns the last `limit` entries and pages backward. `q` keeps entries holding that text, ignoring case, up to 200 characters; a filtered page reads at most 8 MiB of the file, so it may hold fewer than `limit` entries and still have a `nextCursor`. A bad `limit` or `cursor` is 400; a date that isn't one, or has no file, is 404. There is no `level` field or filter, since the server's log lines carry no level. | 4 | today |
| GET | `/logs/{date}/file` | The raw file as a `text/plain` download. | 4 | today |
| DELETE | `/logs/{date}` | Delete one day's file. | 4 | today |

### Metrics

| Method | Path | Purpose and notable fields | Phase | Engine |
|---|---|---|---|---|
| GET | `/metrics` | Prometheus text, `text/plain; version=0.0.4`, with the metric names, format, and meaning of upstream's `/api/dashboard/metrics/text`. `dashboard: view`, from a token or a session. It sends `Cache-Control: no-store` like the rest of v1. | 4 | today |

Upstream serves its metrics at `GET /api/dashboard/metrics/text` to a bearer token whose user has Dashboard: View. Its code there emits two gauges, `uptime_seconds` and `start_time` (epoch milliseconds), and lifetime counters `queries_total`, `no_error_total`, `server_failure_total`, `nx_domain_total`, `refused_total`, `authoritative_total`, `recursive_total`, `cached_total`, `blocked_total`, `dropped_total`, and `clients_total`, and `/api/v1/metrics` writes the same. Upstream's API docs show older names (`total_queries` and so on) and a `guage` typo; the code is what a scraper sees, so Porter copies the code. New metrics may be added, but none of these is renamed. Upstream's `GET /api/dashboard/metrics/json` has no successor; the web UI uses `/stats`.

Porter has no `/api/dashboard/metrics/text`. Nothing scrapes production's metrics today; a scrape added in core-services uses `/api/v1/metrics` with a `pt_` token holding `dashboard: view`, and its queries use the names above rather than the older ones in upstream's docs.

### Devices

Section: `devices`, except a device's group and pause, which need `blocking: modify`.

| Method | Path | Purpose and notable fields | Phase | Engine |
|---|---|---|---|---|
| GET | `/devices` | Devices last seen at or after `since`, an RFC 3339 time (default 7 days ago; anything else is 400 `bad-request`), most recently seen first. `id, name, nameSource (ui, dhcp, reverseDns, none), mac, randomizedMac, vendor { name, block (maL, maM, maS, iab, cid), prefixBits }, addresses, lastSeenAt, online, lease, queriesToday, blockedToday`. `groupId`, the device's blocking group, follows `addresses`, and `pausedUntil`, null when the device has no pause of its own, follows `lease`. | 5, blocking fields in 6 | new |
| GET | `/devices/{id}` | One device, same fields. 404 for an unknown ID. | 5 | new |
| PATCH | `/devices/{id}` | `{ name, groupId }`, returning the device. `name` is trimmed and must then hold 1 to 100 characters and no control characters (422 otherwise); `null` goes back to the automatic name. `groupId` needs `blocking: modify`, and an unknown group is 422. | 5, `groupId` in 6 | new |
| PUT | `/devices/{id}/pause` | `{ minutes }`. Pauses all blocking for this device. `blocking: modify`. | 6 | new |
| DELETE | `/devices/{id}/pause` | Resume. `blocking: modify`. | 6 | new |
| GET | `/vendor-registry` | `{ version, refreshedAt, nextRefreshAt, refreshIntervalDays, lastError, registries [{ block, entries }] }`. `version` is a hash of the rows in use, null with `registries` empty when no copy could be read. `refreshedAt` is the last successful download, by Porter or by the script that made the snapshot. `lastError` says why the last download failed, and is null after one succeeds. | 5 | new |
| PATCH | `/vendor-registry` | `{ refreshIntervalDays }`, a whole number from 1 to 365 (422 otherwise). Returns the `GET` body. | 5 | new |
| POST | `/vendor-registry/refresh` | Download the registries from IEEE now, or join the download already running. 202, then a `notice`: `info` when the table changed or was already current, `error` with the reason when the download was refused. | 5 | new |

`online` means seen in the last 10 minutes, the mockup's threshold. `lease` is the device's lease with the latest expiry, `{ scope, address, type (dynamic, reserved), expiresAt }`, or null. `queriesToday` and `blockedToday` count the device's queries since the server's midnight, and are 0 while history hides addresses. `addresses` are most recent first, at most 8.

Where devices come from:

- A device on Porter's segment is keyed by its MAC, from the host's ARP table (`/proc/net/arp`, read every minute) and from unexpired DHCP leases. `mac` is null for a device known only by the address its queries come from: one behind another router. Only a private IPv4 address makes such a device, since an IPv6 query comes from an address the ARP table can't tie to a MAC. When the ARP table later shows that address with a MAC, the address-only device merges into the MAC's device, keeping a name given in the web UI.
- A device is seen when a DNS query arrives from one of its addresses, when it takes a DHCP lease, and when it first appears in the ARP table. An ARP entry alone doesn't keep a device seen, because the kernel keeps a neighbor's entry long after it leaves.
- The name is the one given in the web UI, then the lease's host name, then the PTR name of the device's newest IPv4 address, which Porter asks itself for in-process and asks again daily or when the address changes.
- A device unseen for 90 days is forgotten, unless it was named in the web UI. Devices are kept in `porter.db` in the config folder, so a backup's `porter` part holds them.

`vendor` comes from the five IEEE registries, which Porter bundles and refreshes:

- The registries are MA-L (`oui.csv`, 24-bit prefixes), MA-M (`mam.csv`, 28-bit), MA-S (`oui36.csv`, 36-bit), IAB (`iab.csv`, 36-bit), and CID (`cid.csv`, 24-bit). Each stored row keeps the registry it came from. A MAC takes its longest matching prefix, so a 36-bit block beats the 24-bit OUI that contains it.
- `vendor` is null when nothing matches. The web UI shows the block beside the name for MA-M, MA-S, and IAB matches, because a small-block registrant is often a module or design house rather than the device's maker. A CID match shows as the name followed by "· CID", since a CID holder makes locally administered addresses and assigns no unique ones. The registry's vendor string `Private` shows as "Private registration".
- `randomizedMac` is true when the locally administered bit is set and no registry row matches. The bit alone isn't enough: CID holders make locally administered addresses, and eighteen pre-IEEE MA-L rows, such as 3Com's `02608c` and DEC's `aa0000`, also have the bit set. The web UI shows a randomized MAC as a private address.
- A snapshot made by `tools/vendor-registry/update-snapshot.sh` ships with the server in `vendors/`, so the first start works offline. The server also downloads the registries from IEEE every `refreshIntervalDays` (default 30) after the last success, and on `POST /vendor-registry/refresh`. After a failure it tries again in an hour, doubling the wait each time up to the interval, and a restart keeps the wait. No scheduled download starts in the first 5 minutes after the server starts.
- A download asks only the five fixed `https://standards-oui.ieee.org/` addresses, through the server's proxy setting and its own resolver, and follows no redirect: any 3xx, or an answer from another address, fails the download. Each file may hold at most 32 MiB, and the five must arrive within 5 minutes.
- A download replaces the table only after every file passes these checks. A UTF-8 BOM is stripped. A file that looks like an HTML or JSON error page is rejected. The file is read as RFC 4180 CSV, and it is rejected when its header isn't `Registry,Assignment,Organization Name,Organization Address`, when it ends partway through a row, or when any row has fewer than three fields, another registry's name, an assignment that isn't the registry's length in hex, or no organization name; where an assignment repeats, the first row wins. Each registry needs a minimum row count: MA-L 10,000, MA-M 1,000, MA-S 1,000, IAB 1,000, and CID 100. A total more than 10% below the count in use is rejected. A version hash over the sorted entries means an unchanged download changes nothing but `refreshedAt`. The bundled snapshot passes the same checks when it loads.
- A download that passes is stored gzipped in `porter.db`, with the schedule and last error, and is read at the next start unless the bundled snapshot is newer. On any failure the table in use stays.
- The registries' address column, which holds the country, isn't kept.

### DHCP

Section: `dhcp`. Scopes are keyed by name, and leases and reservations by MAC within a scope; a MAC in a path takes the forms a body does (`3C:24:F0:12:34:56`, `3C-24-F0-12-34-56`, or 12 hex digits), and one that isn't a MAC is 404. Every `DELETE` here needs `dhcp: delete`, releasing a lease and returning a declined address included. Every write saves the scope to `porter.db` before it answers.

Two writes need more than `dhcp: modify`, each checked before anything changes:

- With `addToZone` on, the engine writes each lease's and reservation's A record into the zone that covers `domainName`, and its PTR record into the zone that covers that address's own reverse name, which may be a zone above the scope's subnet or one inside it. Where that zone is missing, or copies its records, the engine makes a primary zone: the domain's, or the reverse zone of the address's first ceil(prefix / 8) octets, so a /20 scope gets one per /24 and a /26 one per address. A copying zone that already has that name gets nothing written. So a `POST` with `addToZone` on, or a `PUT` that turns it on or changes `domainName`, `firstAddress`, `lastAddress`, or `subnetMask` while it's on, needs what a record's `ptr` option needs: `zones: modify` in the caller's own permissions (a token's set included), plus `modify` on every existing zone the engine would write for any address in the range, which for a token is its maker's grant. The domain's zone is checked only when the domain changes. A missing grant is 403 `forbidden` naming `zones`, `modify`, and the zone, or `zone` null when the engine would make one. A scope keeping its domain and range needs nothing more, and scopes saved before this rule are left as they are.
- A `PUT` whose `reservations` leaves out a reservation the scope has needs `dhcp: delete`, a token's set included, as removing that reservation on its own would. Without it the `PUT` is 403 `forbidden` naming `dhcp` and `delete`.

| Method | Path | Purpose and notable fields | Phase | Engine |
|---|---|---|---|---|
| GET | `/dhcp/scopes` | By name: `name, enabled, firstAddress, lastAddress, router, leaseSeconds, addToZone, domainName, counts { dynamic, reserved, excluded, free }`. `excluded` counts the range's addresses that exclusions cover, `reserved` the other addresses a reservation or a reserved lease holds, `dynamic` the rest that an unexpired dynamic lease holds, and `free` what's left. | 5 | today, counts computed in the API |
| POST | `/dhcp/scopes` | Create, with the full scope body. 201 with the scope, which starts turned off. 409 `conflict` when another scope has the name, ignoring case. The web UI duplicates a scope by reading one and posting it under a new name and range; `enabled` and `interfaceAddress` in a body are ignored. | 5 | today |
| GET | `/dhcp/scopes/{name}` | The full scope (below). | 5 | today |
| PUT | `/dhcp/scopes/{name}` | Replace, with the full scope body. A different `name` renames. 409 `conflict` when an enabled scope's subnet (its network or mask) would change; turn it off first. | 5 | today |
| PATCH | `/dhcp/scopes/{name}` | `{ enabled }`, returning the scope. Turning a scope on takes the first interface address in its subnet, or, when none is, listens on every address for relayed requests (`interfaceAddress` `0.0.0.0`), and binds port 67. 409 `port-in-use` when port 67 can't be bound, and 409 `conflict` when the address in the subnet came from another DHCP server or the host has no static address. | 5 | today |
| DELETE | `/dhcp/scopes/{name}` | Delete the scope, releasing its leases. 204. | 5 | today |
| GET | `/dhcp/leases` | Every scope's unexpired leases, by scope name and then address: `scope, address, mac, hostname, type (dynamic, reserved), expiresAt, deviceId`. `deviceId` is null until the device registry has seen the MAC. | 5 | today |
| GET | `/dhcp/scopes/{name}/leases` | One scope's leases, same fields. | 5 | today |
| DELETE | `/dhcp/scopes/{name}/leases/{mac}` | Release a lease. 204. A reservation for the MAC stays, so the device gets the same address back. | 5 | today |
| GET | `/dhcp/scopes/{name}/reservations` | By address: `mac, address, hostname, comment`. | 5 | today |
| POST | `/dhcp/scopes/{name}/reservations` | `{ mac, address, hostname, comment }`, or `deviceId` in place of `mac` to reserve for a device (422 under `deviceId` for an unknown device, one known only by address, or both fields given). `address` null takes the address the MAC's lease in the scope holds (422 when it holds none). When the MAC holds a dynamic lease on that address, the lease becomes reserved in place; a lease on another address moves at its next renewal. This is how "Reserve" on a lease and "Always give it" on a device work. 201 with the reservation. 409 `conflict` when the MAC already has a reservation in the scope, or another MAC's reservation or unexpired lease holds the address. | 5 | today |
| PUT | `/dhcp/scopes/{name}/reservations/{mac}` | `{ address, hostname, comment }`, replacing the reservation's. 409 as for `POST`. The device's lease moves to a new address at its next renewal. | 5 | today |
| DELETE | `/dhcp/scopes/{name}/reservations/{mac}` | Remove a reservation. 204. A live lease for that MAC becomes dynamic ("Make dynamic"). | 5 | today |
| GET | `/dhcp/scopes/{name}/declined-addresses` | Addresses a client declined because another host answered on them, held out of the pool: `address, returnsAt`. A hold lasts a day and is kept in `porter.db`, so it outlasts a restart. | 5 | today |
| DELETE | `/dhcp/scopes/{name}/declined-addresses/{address}` | Return a declined address to the pool now. 204; 404 when the address isn't held. | 5 | today |

The full scope, in the order the API writes it:

- `name`; `enabled` and `interfaceAddress` (null while off), both read only.
- `firstAddress`, `lastAddress`, `subnetMask`, `router`. IPv4 only. The mask is contiguous with a prefix of /1 to /30; the range lies in one subnet, the first address after the network's own and the last before its broadcast address; the router, if any, is in the subnet; and no other scope's range shares an address with this one (422 under `firstAddress`, naming that scope).
- `exclusions [{ firstAddress, lastAddress }]`, inside the range.
- `leaseSeconds`, whole minutes from 60 seconds to 999 days, 23 hours, and 59 minutes, the engine's limit. `offerDelayMs` (0 to 65535). `pingCheck { enabled, timeoutMs (1 to 65535), retries (1 to 255) }`.
- `useThisServer` and `dnsServers`. With `useThisServer`, a body's `dnsServers` is ignored and the response lists the address of this server clients are given.
- `domainName` (null for none), `searchDomains`, `ntpServers`, `ntpServerNames`.
- `addToZone`, `addToZoneTtl`, and `addToZoneOverwrite`, whether a dynamic lease's records replace records already at its name.
- `reservedOnly`, and `reservations [{ mac, address, hostname, comment }]`: inside the range and outside every exclusion, one per MAC and per address, with a unicast MAC; `hostname` and `comment` at most 255 bytes, with no control characters, trimmed, and null when empty.
- `staticRoutes [{ destination, router }]`, `destination` a network such as `172.16.0.0/12` with no bits past its prefix.
- `bootServerAddress` (the next server, siaddr), `bootServerName` (sname, at most 63 printable ASCII characters), `bootFile` (at most 127), `tftpServers`, `winsServers`, `capwapControllers`.
- `vendorInfo [{ identifier, information }]`, one per vendor class identifier, and `customOptions [{ code (1 to 254), value }]`, values in hex, at most 255 bytes each.
- `blockLocallyAdministeredMacs`, which refuses addresses to clients whose MAC has the locally administered bit set, and `ignoreClientIdentifier`, which keys leases by MAC rather than the client identifier option.

Every field is required on `POST` and `PUT`, and nullable text may be null. A name must be 1 to 64 characters, with no control character, none of `/ \ : * ? " < > |`, and no space or dot at either end; a `PUT` that keeps a scope's name doesn't check it again, so a scope upstream named otherwise can still be changed. Lists hold at most 255 entries and `dnsServers` at most 254, as the scope file stores their lengths in a byte, and every text fits the file's 255-byte strings. Addresses are dotted IPv4, and `0.0.0.0` isn't one, since the file stores it as no address.

### Blocking

Domain rule values match the name and every subdomain; `*.example.com` matches subdomains only. Input in hosts form (`0.0.0.0 x`) or Adblock form (`||x^`) is normalized to a domain. Pattern rules are .NET regular expressions over the lowercase name, compiled with `RegexOptions.NonBacktracking` so a bad pattern can't stall resolution; a pattern that mode can't run is a 422. Rules beat lists. Between rules, the most specific scope wins (device over group over everyone), and allow wins a tie at one scope, so "Block for this device" still blocks a name everyone is allowed. A list's or rule's `hitsToday` counts the names it decided since the server's midnight, or since the server started if later, and is kept in memory only. A `PATCH` here changes only the fields it sends: one left out or sent as `null` keeps its value, and an empty `comment` clears it. Section: `blocking`.

| Method | Path | Purpose and notable fields | Phase | Engine |
|---|---|---|---|---|
| GET | `/blocking/lists` | `id, name, url, file, action (block, allow), format (adblock, hosts, domains, regex), enabled, entryCount, hitsToday, lastUpdatedAt, lastError`. One of `url` and `file` is set: an http or https address, or the name of a file in the config folder's `blocklists/`, read again at each update. | 6 | new |
| POST | `/blocking/lists` | `{ url or file, name, action }`. `file` is a file name alone: a path, a separator, or a file URL is 422 `validation-failed`, so a list can't read a file anywhere else. `name: null` reads it from the list header. 201 at once; the download or read runs in the background and ends with a `notice`. New lists join Everyone. | 6 | new |
| PATCH | `/blocking/lists/{id}` | `{ name, url or file, enabled }`. A new `url` or `file` drops the cached copy. | 6 | new |
| DELETE | `/blocking/lists/{id}` | Removes it from every group and deletes its cached download. | 6 | new |
| POST | `/blocking/lists/{id}/update` | Download now. 202, then a `notice`. | 6 | new |
| POST | `/blocking/lists/update` | Download every enabled list now. 202, then a `notice`. | 6 | new |
| GET | `/blocking/list-presets` | Well-known lists: `family, name, url, format, description`. Static data in the server. | 6 | new |
| GET | `/blocking/groups` | `id, name, listIds, deviceCount, builtIn`. Everyone is built in and can't be deleted. | 6 | new |
| POST | `/blocking/groups` | `{ name, listIds }`. | 6 | new |
| PATCH | `/blocking/groups/{id}` | `{ name, listIds }`. A matrix checkbox sends the group's whole `listIds`. | 6 | new |
| DELETE | `/blocking/groups/{id}` | Its devices move to Everyone. | 6 | new |
| GET | `/blocking/rules` | Keyset-paged. Filters: `action`, `kind`, `scope` (`everyone`, `group:{id}`, `device:{id}`), `q`. `id, action (allow, block), kind (domain, pattern), value, scope { type, id, name }, hitsToday, createdAt, comment`. | 6 | new |
| POST | `/blocking/rules` | `{ action, kind, value, scope, comment }`. 409 `conflict` when the same rule exists at that scope. The query detail's Allow and Block buttons and the palette's "Allow for everyone" use this. | 6 | new |
| PATCH | `/blocking/rules/{id}` | `{ action, value, scope, comment }`. | 6 | new |
| DELETE | `/blocking/rules/{id}` | Remove a rule. | 6 | new |
| POST | `/blocking/rules/import` | `{ action, scope, format (lines, json), text }`. `lines` takes domains, hosts lines, Adblock lines, and `#` comments. Returns `{ added, duplicates, invalid }`, with the first 20 invalid lines. | 6 | new |
| GET | `/blocking/rules/export` | `format=json` (default) gives every rule with its scope, and round-trips through import. `format=lines` with `action` and `scope` gives a plain domain list for other tools. | 6 | new |
| GET | `/blocking/check` | `domain`, optional `device`. One verdict per group, plus the device's when given: `{ groupId, deviceId, verdict (blocked, allowed), matched: { source (rule, list), ruleId, listId, listName, rule }, unusedMatches: [{ listId, listName, rule }] }`. `unusedMatches` are lists that would match but the group doesn't use. Ignores any pause. | 6 | new |
| GET | `/blocking/settings` | `answer (zeroAddress, nxDomain, customAddress), customAddresses, answerTtl, updateIntervalHours, txtReport, bypassNetworks`. | 6 | partial: AdvancedBlockingApp has each, per group; one global set is new |
| PUT | `/blocking/settings` | Same body. | 6 | partial |
| GET | `/blocking/pause` | `{ paused, until, devices: [{ deviceId, until }] }`. `until` is null when paused indefinitely or not paused. | 6 | new |
| PUT | `/blocking/pause` | `{ minutes }`; `null` pauses until resumed. Covers lists, rules, and patterns for the whole network. | 6 | new: the engine's pause skips AdvancedBlockingApp |
| DELETE | `/blocking/pause` | Resume. `blocking: modify`. | 6 | new |

### Query log

Section: `logs`.

| Method | Path | Purpose and notable fields | Phase | Engine |
|---|---|---|---|---|
| GET | `/queries` | Keyset-paged, newest first, as `{ items, nextCursor }`. Filters: `from, to, device, domain, result (blocked, resolved, cached, local, dropped), type, rcode, protocol (udp, tcp, tls, https, quic)`. Items: `id, at, device { id, name }, clientAddress, name, type, result, rcode, protocol, durationMs, answer [{ type, ttl, data }], blocked { source (list, rule, pattern, upstream), listId, listName, ruleId, rule, scope }, via { source (forwarder, root), forwarder }, zone`. | 7 | new: QueryLogsSqliteApp logs by IP, pages by offset, and records no list, rule, or forwarder |
| GET | `/queries/counts` | Same filters, with `result` left out of the count. `{ total, byResult { blocked, resolved, cached, local, dropped } }` for the result chips and the "Showing N of M" line. Filtered by time and device alone, it sums the 15-minute statistics for the whole buckets in the range and counts rows only in the part-buckets at each end, within the span of stored queries; so it also counts queries no row was written for, such as those answered while query history was off, and drops the rate limit turned away. A `domain` filter reads through the reversed-name index; `type`, `rcode`, or `protocol` without `domain` or `device` reads every row in the time range. The web UI asks for it after the page loads. | 7 | new |
| GET | `/queries/export` | Same filters as `GET /queries`. Every match as streamed `text/csv`, newest first: `at, client, device, name, type, result, rcode, protocol, durationMs, answer, blockedBy, via`, where `via` is the forwarder's address or `root`. A cell a spreadsheet would run as a formula gets a leading apostrophe. | 7 | new |
| GET | `/queries/domains` | Same filters as `GET /queries`, `result` included. Each name the matching queries asked for, once, keyset-paged as `{ items, nextCursor }`, most asked first and then by name. Items: `name, queries, devices, firstAt, lastAt, byResult { blocked, resolved, cached, local, dropped }, blocked`, where `queries` counts the matching queries for the name, `byResult` adds up to it, and `blocked` is what blocked the most recent blocked one among them, in the shape of a query's `blocked`, or null when none was. `devices` counts a known device once by its id and any other client once per address, or per hashed address while history hides addresses, so a device that became known partway through the range counts twice. The cursor holds the newest query the first page counted, so later pages count the same queries and no name moves between pages. Every page groups every row the filter reads, so it costs the same however far in it starts: about 0.8 s on an Apple M3 for a week of a million rows and 90,000 names with no `domain` or `device`, and about 0.1 s for one device or one day. A `domain` filter reads through the reversed-name index and a `device` filter through the device index. A bad `cursor` or `limit` is 400. | 7 | new |
| GET | `/queries/domains/export` | Same filters. Every name `/queries/domains` would list, as streamed `text/csv` in the same order: `name, queries, devices, firstAt, lastAt, blocked, resolved, cached, local, dropped, blockedBy`, with cells escaped as the query export's are. The names are grouped in one read rather than a page at a time. | 7 | new |
| DELETE | `/queries` | Delete all query history. The statistics stay. | 7 | new: QueryLogsSqliteApp had its own |

`domain` matches the name and its subdomains (`doubleclick.net` finds `ad.doubleclick.net`) through an index on the reversed name. There is no substring match, since that would scan every row in the time range. `id` is a number that grows with each query, so a page is read by id and costs the same however far back it starts. `device` is null for a client that isn't a known device, and both it and `clientAddress` are null for entries stored with a hashed address. `result` maps the engine's response types: authoritative is `local`, recursive is `resolved`, cached is `cached`, every blocked type is `blocked`, and a query the server sent no answer to is `dropped`. `rcode` is the engine's response code in lowerCamel, and null for `dropped`. The `rcode` filter never matches a dropped query. A dropped query is listed when its question was read: the server chose not to answer it, as when the resolver is too busy, or the packet was itself an answer. A query the rate limit turned away is only counted in the statistics, since listing it would write a row for every query in the flood the limit is there to shed, and one dropped before it was read has no name to list. A dropped query has no `answer`, `blocked`, or `via`, and its `durationMs` is how long the server held it before giving up. `answer` holds the first 8 records. `listName` is null once the list is removed, and `scope` is null for a list and for a rule since removed. `zone` is set for `local`. `via` says where a `resolved` or `cached` answer came from, and is null for every other result. `source` is `forwarder` when a forwarder gave it, whether one of the server's own, a forwarding rule's, or a forwarder zone's, and `forwarder` is then its address as configured. `source` is `root` when the server resolved the name itself, from the root servers or a local zone's delegation, and `forwarder` is then null. A cached answer names the source of the answer that filled the cache, which the cache keeps with each record and saves in its file. Every client waiting on one shared resolution gets its source. For a name reached through a CNAME, `via` names the source of the answer to the name asked. `via` is null when the source isn't known, as for a failure the server made up itself. A cache file saved before `via` was recorded reads as it did: its forwarded entries name their forwarder, but one resolved from the root servers names the last name server asked, as a `forwarder`, until it expires.

### Statistics

Section: `dashboard`.

| Method | Path | Purpose and notable fields | Phase | Engine |
|---|---|---|---|---|
| GET | `/stats` | `from, to` or `days`, `bucket (15m, 1h, 1d), device`. `{ from, to, buckets [{ start, date, local, cached, resolved, blocked }], totals { queries, devices, local, cached, resolved, blocked }, rcodes { noError, nxDomain, serverFailure, refused, dropped }, previous { totals, rcodes } }`. `from` and `to` are the span counted. `date` is the server's date of a `1d` bucket and null in the others. `previous` covers the equal span just before `from`. `15m` is allowed for spans up to 7 days, `1h` up to 90 days. | 7 | new: upstream's StatsManager, now deleted, kept minutes for the last hour, hours for the last day, and days after that |
| GET | `/stats/top` | `kind (blockedDomains, domains, devices), from, to` or `days`, `device, limit` (10 unless given, at most 100). `{ items }`, each `name, device { id, name }, queries, blocked, blockedBy`: names carry `name`, devices carry `device`, and blocked names carry `blockedBy`, what blocked the name most recently, in the shape of a query's `blocked`. `device` narrows the two lists of names and is a 400 with `devices`. | 7 | partial: top lists exist; per-device data and list attribution are new |
| GET | `/stats/domains/{name}` | `from, to` or `days`. `{ queries, devices, blocked }` for the name and the names under it, for the query detail's "seen N times today, from M devices", which asks with `days=1`. | 7 | new |
| DELETE | `/stats` | Delete all statistics: the 15-minute counts. The query history and the `/metrics` totals since start stay. | 7 | today |

`from` and `to` default to the last 24 hours, and `bucket` to the smallest the span allows. `days` (1 to 3650) asks for the server's last that many days instead, today the last of them, from the first one's midnight to the midnight that ends today; it can't be given with `from` or `to`. Buckets are counted from `from`, with zeros where nothing was asked. A `1d` bucket is a server day: the first starts at `from`, each after it at the server's midnight, and each runs to the next, so `days` gives whole days of 23, 24, or 25 hours. `totals.queries` includes dropped queries. The counts come from 15-minute buckets per device, kept as long as `statsRetentionDays` says. The lists of names and a name's totals come from the query rows, so they go back only as far as query history is kept, and are empty with query history off. With addresses hidden, every count is under no device. The first start copies the older per-minute statistics into the buckets under no device, and a day that has only its summary left into one bucket at the day's start.

The Overview's note that a forwarder timed out comes from `/settings/forwarders/health` (phase 8).

### Zones

Zone names in paths are as stored: lowercase, no trailing dot (`1.168.192.in-addr.arpa`); a path in another case, with the dot, or in Unicode names the same zone. A path can't name the root zone, so the API neither makes nor serves one. Zones answer `type` as `primary`, `secondary`, `stub`, or `forwarder`. Section: `zones`, with per-zone grants as described under [Permissions](#permissions); a flag in a row below means that flag on the zone. The zone permission endpoints are under [Users and permissions](#users-and-permissions).

| Method | Path | Purpose and notable fields | Phase | Engine |
|---|---|---|---|---|
| GET | `/zones` | `name, type, enabled, dnssec (unsigned, nsec, nsec3), serial, lastModifiedAt, sync { primaryServers, failed, expired, validationFailed }, expiresAt, notifyFailed`. `sync` and `expiresAt` are null for primary and forwarder zones; `expired` is also true before a copy's first refresh, and `validationFailed` (a failed ZONEMD check) is false for stub zones. `notifyFailed` lists the servers the last NOTIFY didn't reach. | 4 | today |
| GET | `/zones/{name}` | One zone, same fields. | 4 | today |
| POST | `/zones` | `{ name, type }` plus `primaryServers, transferProtocol (tcp default, tls, quic), tsigKey, validateZone` for secondary, `primaryServers` for stub, `forwarder { protocol (udp default, tcp, tls, https, quic), address, dnssecValidation, proxy { type (default, none, http, socks5), address, port, username, password } }` for forwarder, and an optional `zoneFile` for primary, whose SOA and NS replace the made ones when it has them. `name` may be an address or a network, for its reverse zone. An empty `primaryServers` finds the primaries by NS lookup; a stub zone's must be on port 53. `tsigKey` names a key under `/settings/tsig-keys`. A field another type takes is a 422. 201 with the zone; 409 `conflict` when the name is taken; 422 under `primaryServers` when no primary answers with the zone's SOA, and under `zoneFile` as for import, with no zone made. | 4 | today |
| PATCH | `/zones/{name}` | `{ enabled }`. Returns the zone. | 4 | today |
| DELETE | `/zones/{name}` | Delete, with the zone's grants. 204. Bulk delete calls this once per zone. | 4 | today |
| POST | `/zones/{name}/clone` | `{ name }` of the new zone, as for create. `zones: modify` and `view` on the source zone, which must be primary or forwarder (409 otherwise). The clone takes the source's records, options, and grants, leaving out DNSSEC records, and its SOA names the responsible person a new zone gets (`zoneDefaults.responsiblePerson`), since a clone is a new zone. 201 with the clone. | 4 | today |
| POST | `/zones/{name}/convert` | `{ type }`: primary to forwarder, secondary to primary or forwarder, forwarder to primary; anything else is 422 under `type`. `zones: delete` and `delete` on the zone, as upstream asks, since the new type drops what it can't hold: a forwarder keeps no SOA or NS, a primary no FWD records, and a former forwarder gets the SOA and NS a new primary zone gets. Options carry over where the new type has them. A signed primary is 409 until unsigned, since its keys would be lost. Returns the zone. | 4 | today |
| POST | `/zones/{name}/resync` | Secondary and stub: fetch the whole zone again. 202, and 409 for other types. | 4 | today |
| GET | `/zones/{name}/file` | The zone file as `text/dns; charset=utf-8`, with `Content-Disposition: attachment`. Serves both export and "Edit as zone file". A record's comment follows `; `, and a disabled record's comment is a JSON object of `disabled` and `comments`, so the file imports back unchanged. | 4 | today |
| PUT | `/zones/{name}/file` | A `text/dns` or `text/plain` body of at most 16 MiB replaces every record with the file's, the SOA's serial still counting up. Returns `{ imported }`, the records the file held, leaving out glue outside the zone and DNSSEC records. 422 under `file` names the first line that can't be read, a record outside the zone, or a class other than IN; when the zone refuses a record partway, it goes back to how it was and the 422 says so. 409 for secondary and stub zones. | 4 | today, with the restore on refusal new |
| POST | `/zones/{name}/import` | The zone file as a `text/dns` or `text/plain` body, or as `file` in a multipart upload. Adds records; `overwrite=true` replaces the record sets the file has. Returns and refuses as `PUT /file` does, and one space after a comment's `;` is spacing, not comment. | 4 | today |
| GET | `/zones/{name}/options` | `queryAccess { mode, networks }`, `transfer { mode, networks, tsigKeys }`, `notify { mode, servers }`, `updates { mode, networks, policies [{ tsigKey, names, types }] }`, `primary { servers, transferProtocol, tsigKey, validateZone }`, and `tsigKeyNames`. Modes: query access `nobody, anyone, privateNetworks, zoneNameServers, listed, zoneNameServersAndListed`; transfer and updates `nobody, anyone, zoneNameServers, listed, zoneNameServersAndListed`; notify `off, zoneNameServers, listed, zoneNameServersAndListed`. `listed` uses the section's `networks` (an access list) or notify's `servers` (IP addresses). Any update policy also makes an update need a policy's TSIG key and touch only its `names` (in the zone; `*.` and a name covers the names below it) and `types` (or `ANY`). Stub zones have only query access and `primary`; secondary zones have `policies` null; `primary` is null for primary and forwarder zones, and a stub's has only `servers`. `tsigKeyNames` is read only: the name of every TSIG key the server has, so a zone editor without `settings: view` can pick one; no secret is in it. | 4 | today |
| PUT | `/zones/{name}/options` | Same body, every section the zone's type has required and the rest null; `tsigKeyNames` is ignored. A mode naming the zone's own name servers is a 422 where the type has none: for query access in stub and forwarder zones, transfer and notify in forwarder zones, and updates in secondary and forwarder zones. A TSIG key must exist under `/settings/tsig-keys`, unless the zone already names it. `delete` on the zone, as upstream asks, since these settings decide who may read and change it. Returns the new options. | 4 | today |
| GET | `/zones/{name}/records` | Keyset-paged, in DNSSEC's canonical name order, then by type. `name` keeps one name, `type` keeps a type (repeatable), and `dnssec=true` adds the records signing makes (DNSKEY, RRSIG, NSEC, NSEC3, NSEC3PARAM). Items: `id, name, type, ttl, data, enabled, comment, expirySeconds, lastModifiedAt`. A bad filter, `limit`, or `cursor` is 400. | 4 | today |
| POST | `/zones/{name}/records` | `{ name, type, ttl, data, enabled, comment, expirySeconds, ptr }`. 201 with the record and its `id`. `ptr: true` on an A or AAAA record also writes its PTR record (see below); on another type it is a 422 under `ptr`. `ttl` absent takes the server's default for the type; `enabled` defaults to true. 409 `conflict` when the record exists, or the name already has the CNAME, DNAME, or APP record it holds one of. | 4 | today |
| PUT | `/zones/{name}/records/{id}` | Replace, with the same body; `name` may change, `type` may not. `ptr: true` moves the PTR record to the new address and name, which needs more grants (see below). Returns the record with its new `id`. 409 `conflict` when the record changed since it was read. | 4 | today |
| PATCH | `/zones/{name}/records/{id}` | `{ enabled, comment }`, a merge patch. Returns the record. 409 as for `PUT`. | 4 | today |
| DELETE | `/zones/{name}/records/{id}` | Delete a record, and an A or AAAA record's PTR record (see below). 404 when no record has that `id`; 409 for the SOA and the records signing makes. | 4 | today |
| GET | `/zones/{name}/dnssec` | `{ status (unsigned, nsec, nsec3), nsec3Iterations, nsec3SaltLength, dnskeyTtl, keys }`; the NSEC3 fields are null unless the proof is NSEC3, and `dnskeyTtl` is null while unsigned. Keys `[{ keyTag, type (ksk, zsk), algorithm, keySize, state, retiring, rolloverDays, stateChangedAt, nextStateAt, nextRolloverAt }]`, KSKs first. | 4 | today |
| POST | `/zones/{name}/dnssec/sign` | `{ algorithm, keySize, proof, nsec3Iterations, nsec3SaltLength, zskRolloverDays, dnskeyTtl, kskPem, zskPem }`. Returns the `GET` body. 409 when signed already. | 4 | today |
| POST | `/zones/{name}/dnssec/unsign` | Unsign the zone. Returns the `GET` body. | 4 | today |
| PUT | `/zones/{name}/dnssec` | `{ proof, nsec3Iterations, nsec3SaltLength, dnskeyTtl }`, `proof` and `dnskeyTtl` required. Switches between NSEC and NSEC3 and changes the NSEC3 parameters and DNSKEY TTL. A new DNSKEY TTL is 409 until every key is ready or active. Returns the `GET` body. | 4 | today |
| GET | `/zones/{name}/dnssec/ds` | `{ items }`, one per KSK in the DNSKEY set: `keyTag, algorithm, state, retiring, publicKey, digests [{ digestType (SHA256, SHA384), digest, record }]`. `record` is the DS data for the parent's zone file; `state` is null for a key whose private key this server lacks. 409 while unsigned. | 4 | today |
| POST | `/zones/{name}/dnssec/keys` | `{ type, algorithm, keySize, rolloverDays, pem }`: generates a key, or adds `pem`. 201 with the key, in state `generated`. | 4 | today |
| PATCH | `/zones/{name}/dnssec/keys/{keyTag}` | `{ rolloverDays }`. Returns the key. | 4 | today |
| DELETE | `/zones/{name}/dnssec/keys/{keyTag}` | Delete a key that isn't published yet; any other is 409. | 4 | today |
| POST | `/zones/{name}/dnssec/keys/publish` | Publish every generated key; 409 when none is waiting. Returns the `GET` body. | 4 | today |
| POST | `/zones/{name}/dnssec/keys/{keyTag}/activate`, `/rollover`, `/retire` | Activate a ready KSK once the parent serves its DS; make a successor for a ready or active key and retire the key once the successor takes over; retire a key now, which needs another active key of its type. 409 when the key's state doesn't allow it. Return the `GET` body. | 4 | today |

Records:

- A record's `name` is relative to the zone, `@` for the zone itself. A request's `name` is taken in full when it ends in a dot, and must be in the zone. The `id` encodes the name, type, and a digest of the data, so it changes when they do. An `id` this API didn't give is 404; one that matches no record now is 409 for `PUT` and `PATCH`, since the record changed, and 404 for `DELETE`. A page's `nextCursor` is the `id` of its last record, so a cursor still works after that record is deleted.
- Only primary and forwarder zones take changes; the rest are 409. Adding, changing, and deleting each count the SOA serial up by one.
- A 422 names each field at fault, data fields under `data.{field}`. Besides each type's own checks, these are refused: a name outside the zone; a CNAME at a name holding other records, any record at a name holding a CNAME (both under `name`), and a CNAME or DS at the zone's own name; the types signing makes, meta types such as `OPT` and `AXFR`, a second SOA, and FWD outside forwarder zones (under `type`); a TTL over 2,147,483,647 or the SOA's expire, and a TTL on an FWD record, which has none; a comment over 255 UTF-8 bytes; `expirySeconds` of 0 (null means it never expires; the SOA can't expire); and, in a signed zone, a turned-off record (under `enabled`) or an ANAME or APP record.
- The SOA is changed with `PUT`. A higher `serial` is taken as given; any other counts the current one up by one. `retry` can't exceed `refresh`, nor `refresh` `expire`. It can't be turned off or deleted.
- Changing an A or AAAA record updates the hints of SVCB and HTTPS records at that name that keep them automatic.
- `ptr: true` keeps upstream's automatic PTR option, which Boss kept. Adding the record points the address's reverse name at the record's full name, replacing any PTR records there, with the record's TTL and expiry, in the zone that covers the reverse name. When none does, it makes the /24 (IPv4) or /64 (IPv6) primary zone, granted as any new zone. It needs `modify` on that reverse zone, or `zones: modify` to make one, and a primary or forwarder reverse zone (409 otherwise). Replacing with `ptr: true` first deletes every PTR record at the old address, which also needs `delete` on that reverse zone, and `zones: delete` in a token's own set. A missing flag is a 403 naming it and the reverse zone (`zone` null when one would be made), and nothing changes. Replacing without `ptr` and `PATCH` leave PTR records alone. Deleting an A or AAAA record deletes the PTR record at its address that points at its name, when the caller holds `delete` on that reverse zone; otherwise the PTR record stays and the delete still succeeds.

Record `data` is an object per type, named for the type's fields. Domain names in data are written in full, lowercase, without the trailing dot, and the root as `.` where a type allows it. Mnemonics are read in any case, with dashes or underscores.

| Type | `data` |
|---|---|
| A, AAAA | `{ address }` |
| NS | `{ nameServer, glue }`. `glue` lists addresses for a name server under a delegation; the zone's own name servers take none. |
| CNAME, DNAME, ANAME, PTR | `{ target }`. A CNAME or DNAME can't point at its own name, nor a DNAME below it. |
| MX | `{ preference, exchange }` |
| TXT | `{ strings }`. A string over 255 bytes is stored as several, cut between characters. |
| RP | `{ mailbox, txtDomain }`. `mailbox` is an email address or `.` for none. |
| SRV | `{ priority, weight, port, target }` |
| NAPTR | `{ order, preference, flags, services, regexp, replacement }` |
| DS | `{ keyTag, algorithm, digestType, digest }`. `algorithm` such as `ECDSAP256SHA256`; `digestType` `SHA1`, `SHA256`, `GOST-R-34-11-94`, or `SHA384`; `digest` in hex, its length checked against the type. |
| SSHFP | `{ algorithm (RSA, DSA, ECDSA, Ed25519, Ed448), fingerprintType (SHA1, SHA256), fingerprint }` |
| TLSA | `{ certificateUsage (PKIX-TA, PKIX-EE, DANE-TA, DANE-EE), selector (Cert, SPKI), matchingType (Full, SHA2-256, SHA2-512), associationData }`. `associationData` is hex, or a PEM certificate it is computed from. |
| SVCB, HTTPS | `{ priority, target, params, autoIpv4Hint, autoIpv6Hint }`. `params` maps each key in presentation form (`alpn`, `no-default-alpn`, `key65333`) to its value, `""` for a key without one. Priority 0 is alias mode and takes no params. An automatic hint holds the A or AAAA records the target has in the zone. |
| URI | `{ priority, weight, uri }` |
| CAA | `{ flags, tag, value }` |
| HINFO | `{ cpu, os }` |
| SOA | `{ primaryNameServer, responsiblePerson, serial, refresh, retry, expire, minimum, serialDateScheme }`. The timers are seconds under their RFC names, as `ttl` is; `responsiblePerson` is an email address. |
| FWD | `{ protocol, address, priority, dnssecValidation, proxy { type (default, none, http, socks5), address, port, username, password } }`. The password is write-only: `GET` gives `passwordSet`, and a `PUT` without one keeps it. |
| APP | `{ app, class, data }`. `class` must be `AutoPtr.App`, whose PTR answers the server makes itself, and `data` a JSON object of `prefix`, `suffix`, and `ipSeparator`; a 422 names the field. `app` is kept as given, `Auto PTR` when empty, and the server ignores it. An APP record of another class, as an imported zone may hold, stays, and queries it covers get SERVFAIL. |
| DNSKEY, RRSIG, NSEC, NSEC3, NSEC3PARAM | Read only, with `dnssec=true`. DNSKEY `{ flags, protocol, algorithm, publicKey, keyTag }`; RRSIG `{ typeCovered, algorithm, labels, originalTtl, signedAt, expiresAt, keyTag, signer, signature }`; NSEC `{ next, types }`; NSEC3 `{ hashAlgorithm, flags, iterations, salt, next, types }`; NSEC3PARAM `{ hashAlgorithm, flags, iterations, salt }`. |
| Any other, such as APL or `TYPE65400` | `{ rdataHex }`, the record data in hex as RFC 3597 writes it. |

DNSSEC: reading the status and DS records needs `view` on the zone, and every change needs `delete` on the zone, as upstream asks. Only primary zones are signed; the others are 409. `algorithm` is one of `RSASHA256`, `RSASHA512` (which also take `keySize`, 1024 to 4096 bits), `ECDSAP256SHA256`, `ECDSAP384SHA384`, `ED25519`, and `ED448`. Signing defaults to `proof: nsec`, `dnskeyTtl` 3600, and `zskRolloverDays` 30 (0 to 365; 0 turns automatic rollover off); NSEC3 takes 0 to 50 iterations and a salt of 0 to 32 bytes, and NSEC refuses both fields. `kskPem`, `zskPem`, and a key's `pem` are PEM private keys for the algorithm, used instead of new ones. A KSK rolls over only by hand, so its `rolloverDays` is 0. `nextStateAt` is when a published or retired key moves on, and `nextRolloverAt` when an active ZSK gets a successor.

### Look up and cache

| Method | Path | Purpose and notable fields | Phase | Engine |
|---|---|---|---|---|
| GET | `/lookup` | `name` (required; an IP address asked for `PTR` becomes its reverse name), `type` (default `A`; a mnemonic in any case or `TYPE65280`; transfers and meta types such as `AXFR`, `OPT`, and `TSIG` are refused), `class` (`IN` default, `CH`, `HS`, `ANY`), `server` (`this` default, `thisUnblocked`, or an address), `protocol` (`udp` default, `tcp`, `tls`, `https`, `quic`), `dnssec` (`true` or `false`), `ecs` (a network), `device`. Returns `{ name, type, class, rcode, flags, elapsedMs, server, protocol, dnssecStatus (disabled, secure, insecure, bogus, indeterminate), how { source (blocked, local, cache, forwarder, root), detail }, answer, authority, additional, text }`. Records are `{ name, type, class, ttl, data }`, with `data` in zone-file form; `additional` leaves out the OPT record, which `text`, dig-style, shows. `flags` lists the header flags set (`qr`, `aa`, `tc`, `rd`, `ra`, `ad`, `cd`). `server` echoes `this` or `thisUnblocked`, or names the server asked with the address it was reached at. A bad parameter is 422 `validation-failed` under its name; `device` is 400 `bad-request`, since asking as a device isn't built. A server that gives no usable answer is 502 `lookup-failed`. A server other than this one needs `dnsClient: modify`. | 4 | partial: `how.detail` is new, and asking as a device isn't built |
| GET | `/cache` | `name` (empty for the root), keyset-paged over the names directly below it, in label order. `{ name, totalEntries, records [{ type, ttlRemaining, data, negative, rcode, stale }], children [{ name, recordCount }], nextCursor }`. `totalEntries` counts the whole cache. A negative entry has `negative: true`, `data` null, and the `rcode` it answers with; a record has `rcode` null. `stale` marks an entry past its TTL kept to serve stale answers. `recordCount` counts entries at the child itself, not below it. A name that isn't one is 422. The query detail's "expires in 4 minutes" reads this. | 4 | today |
| DELETE | `/cache` | `name`, required. Removes the name and everything below it. 404 when nothing was cached there; the root, or no name, is 422 (flush instead). | 4 | today |
| POST | `/cache/flush` | Empty the cache. Returns `{ removed }`, the entries counted just before. `cache: delete`. | 4 | today |

`/lookup` is in the `dnsClient` section and `/cache` in `cache`. `this` hands the query to the server inside the process, as if it came from the caller's own address over `protocol` (`udp` or `tcp` only), so request controllers, recursion access, blocking, and the cache apply as they would to that client. Asking as a device arrives with `device` in phase 6. The query never touches a socket, so the query log and statistics don't count it. `thisUnblocked` is the same with blocking skipped, so the forwarders, zones, and cache answer; it is not the engine's old `recursive-resolver` mode, which resolved from the root with a cache of its own. With `this`, `dnssec` sets the DO bit and `dnssecStatus` reads the response's AD flag and the server's own validation setting. `how.source` comes from how the engine tagged the response: a resolved answer counts as `forwarder` while any forwarder is set, so a conditional forwarder zone's answer shows as `root` when none is.

Asking another server is a request Porter makes on the caller's behalf, so the address is checked before anything is sent. `server` takes the engine's name server format, and `protocol` overrides any scheme in it. A host name is resolved through this server, and every connection then goes to the one address it resolved to. Refused with 422 under `errors.server`: text that doesn't parse, a host with no address, an `http://` or `h3://` URL for `https`, the unspecified address, `0.0.0.0/8`, multicast, the broadcast address, `240.0.0.0/4`, link-local addresses (`169.254.0.0/16`, `fe80::/10`, where cloud metadata services sit), and on this host (loopback or any address of its interfaces) any port the web service listens on, over every protocol, including ports it left in the last two minutes after a settings change. Private and loopback addresses are allowed otherwise, so a router or a resolver on the same host can be asked. DNS over HTTPS is sent by the API itself rather than the engine's client, because the engine's client follows redirects and resolves a redirect's host on its own: the API connects only to the checked address and follows no redirect. That leaves Porter unable to validate DNSSEC over HTTPS, so `dnssec=true` with `https` is 422 under `errors.dnssec`. Other protocols use the engine's client, with Porter validating DNSSEC when asked. Lookups go direct, never through the server's proxy.

### Settings

Each Settings section in the mockup is one resource. `GET` returns it and `PUT` replaces it, matching the page's per-section Save. Section: `settings`, except `/settings/sign-in`, which is `administration` and needs `administration: delete` to change, as upstream's SSO settings do.

A `PUT` checks every field before it changes anything, so a refused one changes nothing, and every field is required except write-only secrets. A change applies to the running server and is in `porter.db` before the response returns, so a restart or a power cut after it keeps it. An error in a list item is reported under its index, such as `keys[1].name` or `ipv4Limits[0].udpPerMinute`, and an error in a nested object under its path, such as `zoneDefaults.nsTtl`. Network lists take addresses and CIDR networks; an access list (`allowedFrom`, `trustedProxies`) also takes entries starting with `!` to refuse, and the first entry that matches decides.

| Path | Fields | Phase | Engine |
|---|---|---|---|
| `/settings/recursion` | `allow (anyone, privateNetworks, listed, nobody), allowedFrom, dnssecValidation, qnameMinimization, randomizeCase, retries, timeoutMs, concurrency, maxStackCount`. `allowedFrom` is the access list `listed` uses; it is kept whatever `allow` says, and this host may always recurse when no entry matches. | 4 | today |
| `/settings/cache` | `maxEntries (0 for no limit), minimumTtl, maximumTtl, negativeTtl, serveStale, serveStaleMaxSeconds (at most 7 days), prefetch` | 4 | today |
| `/settings/server` | `serverName, listenAddresses, ipv6 (whenAvailable, prefer, off), udpPayloadSize, defaultRecordTtl, zoneDefaults { nsTtl, soaTtl, responsiblePerson, minimumRefreshSeconds, minimumRetrySeconds }, transferAllowedFrom, notifyAllowedFrom`. `listenAddresses` takes addresses with an optional port (53 when left out) and needs at least one; port 853 is refused. A change to it restarts the DNS listeners after the response, and is refused with 409 `port-in-use`, changing nothing, when a new address can't be bound on UDP and TCP; the web UI asks before saving one. `responsiblePerson` null means hostadmin at each new zone's own name, and at the server name in the SOA of blocked answers. `udpPayloadSize` (512 to 4096) is the EDNS payload size, API-only on the page. | 4 | today |
| `/settings/encrypted-dns` | `dot, dotPort, doh, dohPort, doq, doqPort, certificatePath, certificatePasswordSet, certificate { subject, issuer, expiresAt }, plainHttpDoh, plainHttpDohPort, proxyProtocolUdp, proxyProtocolUdpPort, proxyProtocolTcp, proxyProtocolTcpPort, trustedProxies, realIpHeader`. `certificate` is read only, and null when no certificate is loaded. `certificatePath` null or empty removes the certificate; a path must name a .pfx or .p12 file that loads with a private key, or the `PUT` is 422 under `certificatePath`. Porter reads the file when the `PUT` sets its path or password and keeps the certificate in `porter.db`, and a start loads it from there, so the file can move or go away after the `PUT`; `certificatePath` then says where the certificate came from. While a file is at the path, Porter reads it again within a minute of it changing, as a renewal does, and keeps the new one. `certificatePassword` is write-only: absent or null keeps the stored one. The ports are API-only on the page. A change to a protocol, a port, or whether a certificate is loaded restarts the DNS listeners after the response. | 4 | today |
| `/settings/rate-limiting` | `ipv4Limits [{ prefixLength, udpPerMinute, tcpPerMinute }], ipv6Limits [...], sampleMinutes, udpTruncationPercent, bypassNetworks`. Each limit is the most queries per minute, averaged over `sampleMinutes`, from one address block; a /32 or /128 block is one device, and 0 sets no limit for that protocol. `udpTruncationPercent` of over-limit UDP queries get an empty truncated answer and the rest are dropped. Loopback is never limited. | 4 | today |
| `/settings/tsig-keys` | `keys [{ name, algorithm, secretSet }]`. `PUT` sends `keys [{ name, algorithm, secret }]`, where `secret` is base64; absent or null keeps the stored secret of a key with that name, or makes a random one for a new key. The `PUT` response adds `generatedSecrets [{ name, secret }]`, the only place a secret is ever returned. A key left out is deleted. | 4 | today |
| `/settings/ui` | `listenAddresses, httpPort, https, httpsPort, certificate (file, selfSigned), certificatePath, certificatePasswordSet, loadedCertificate { subject, issuer, expiresAt }, redirectHttp, http3, trustedProxies, realIpHeader, frameAncestors`. `listenAddresses` are IP addresses without ports, at least one; `0.0.0.0` and `::` mean every address. `https` needs `selfSigned` or a `certificatePath` naming a .pfx or .p12 file that loads with a private key, or the `PUT` is 422 under `certificatePath`; the file is read once and kept in `porter.db`, and `certificatePassword` is write-only, both as for encrypted DNS. A self-signed certificate is made only while `https` is on, and is kept in `porter.db` too. `loadedCertificate` is read only, and null when none is loaded. `http3` is 422 when turned on where the system has no QUIC. `frameAncestors` is the web UI's CSP `frame-ancestors` list: `'none'` alone, or `'self'`, schemes, and hosts; anything else, such as a `;`, is 422. A change to a listener (the addresses, a port, `https`, or, while HTTPS is on, `http3`, `redirectHttp`, or whether a certificate is loaded) restarts the web service after the response, and is refused with 409 `port-in-use`, changing nothing, when a new address and port can't be bound. After a change to the addresses or ports, the web UI keeps answering at the old ones for 2 minutes, except where a new listener holds or overlaps one (the same port under a wildcard address); the old address serves no Unix socket and no single sign-on. | 4 | today |
| `/settings/sign-in` | `oidc { enabled, authority, clientId, clientSecretSet, scopes, metadataAddress, allowSignUp, signUpOnlyMappedGroups, groupMap [{ keycloakGroup, group }] }, idleTimeoutSeconds`. `group` is a local group, checked on `PUT`. On `PUT`, `clientSecret` absent or null keeps the stored one and an empty string clears it. A change to how Porter reaches Keycloak (`enabled`, the addresses, client, secret, or scopes) restarts the web service after the response, unless single sign-on stays off. | 4 | today |
| `/settings/logging` | `queryHistory { enabled, retentionDays, hideAddresses }, statsRetentionDays, serverLog { retentionDays, folder, localTime, logQueries }, loki { url }`. A null `statsRetentionDays` keeps charts forever, and a `serverLog.retentionDays` of 0 keeps every log file. `hideAddresses` stores a keyed hash in place of each client's address and device from then on; rows already stored keep what they hold. `serverLog.logQueries` also writes every query into the server log, apart from query history. An empty `loki.url` sends the server log nowhere. | 7 | partial: hashed addresses, chart retention, and Loki are new |
| `/settings/forwarders` | `forwarders [{ protocol, address }], resolveFromRoot, retries, timeoutMs, concurrency, proxy { type (none, socks5, http), address, port, username, passwordSet, bypass }`. `protocol` is udp, tcp, tls, https, or quic, each forwarder its own. `resolveFromRoot` sets the listed forwarders aside without losing them, and reads true whenever none is listed; false with none listed is a 422. `retries` is 1 to 10, `timeoutMs` 1000 to 10000, and `concurrency` 1 to 10, where 1 asks the forwarders in turn. `proxy.password` is write-only: absent or null keeps the stored one while `username` stays the same, and an empty one clears it. | 8 | partial: upstream's API set one protocol for every forwarder |
| `/settings/forwarders/rules` | `items [{ id, enabled, domains, networks, forwarders [{ protocol, address, dnssecValidation }] }]`, and `PUT` replaces the whole list, numbering the rules by their place. A domain covers the names under it, `*.name` only those under it, and `*` every name the server doesn't serve itself. `networks` are the clients the rule is for, and empty means everyone. The narrowest network holding a client picks its rules, which replace the wider ones for that client, and among those the longest matching domain wins. | 8 | new: AdvancedForwardingApp had these in its config file |
| `/settings/rebinding` | `enabled, privateNetworks, privateDomains, bypassNetworks`. With it on, an answer the server resolved loses each A and AAAA record whose address is in a private network, unless the record's name is a private domain or under one. Answers from the server's own zones and blocked answers are left alone, and so is every answer for a client in `bypassNetworks`. On for a new server, with the private ranges filled in. A first start that imports an upstream config without the app starts with it off, as upstream had it. | 8 | new: DnsRebindingProtectionApp had these in its config file |
| `/settings/tuning` | The low-level settings the mockup leaves to the API: socket buffers, TCP and QUIC timeouts, listen backlog, EDNS client subnet, Unix socket paths. Not built yet. | 4 | today |

The kept apps' work is in the core now. AdvancedForwardingApp's forwarders per domain and client network are `/settings/forwarders/rules`, and DnsRebindingProtectionApp's private networks and domains are `/settings/rebinding`; each takes its settings once from the app's config on the first start. AutoPtrApp has no settings: an APP record whose `class` is `AutoPtr.App` gets its made-up PTR answers from the server itself, whatever `app` it names (see the APP row under [Zones](#zones)). The app's AdGuard upstreams files become rules too, read once at that first start: each line the app could reach becomes a rule for the group's networks, and the log names what it couldn't reach or read. The app's proxy per forwarder isn't carried over.

| Method | Path | Purpose and notable fields | Phase | Engine |
|---|---|---|---|---|
| GET | `/settings/forwarders/health` | `{ items }`, one per listed forwarder: `protocol, address, status (up, down, untested), latencyMs, lastFailureAt, lastError`. The server asks each listed forwarder for the root's name servers every minute, and after each change to the list. A forwarder that goes down or comes back sends a `notice`. | 8 | new |
| GET | `/settings/forwarders/presets` | `{ items }` of well-known resolvers: `name, description`, and the addresses to list for each of `udp, tls, https, quic`. Static data. | 8 | new |
| GET | `/backup` | `parts`, comma-separated: `porter` and `history`; any other name is 422 under `errors.parts`. Returns a zip as an attachment. `settings: delete`, plus each part's own flag (see below). | 4, the database parts in 5 | new: upstream's backup is a zip of its config files |
| POST | `/backup/inspect` | Multipart zip as `file`. Returns `{ parts }`, the parts the file holds, for the restore picker. `settings: delete`. | 4 | new |
| POST | `/backup/restore` | Multipart zip as `file`, plus `parts` as for `GET /backup`. Checks the file, stages each part, returns `{ parts }`, sends a `notice`, and restarts the whole service onto the staged copy. `settings: delete`, plus each part's own flag (see below). | 4, staged in 5 | new |
| DELETE | `/queries`, `/stats` | The Logging section's "Delete all charts and history" calls both (listed above). | 7 | today |

A backup is the database files, so there is no restoring zones or DHCP alone. Besides `settings: delete`, each part needs a flag on its own section. `porter` needs `administration: delete` to download as well as to restore, since `porter.db` holds password hashes, sessions, and keys. `history` needs `logs: view` to download and `logs: delete` to restore. A missing flag is 403 `forbidden` naming the section and flag of the first part, in the order above, that the caller lacks.

- `porter` is `porter.db`: settings, users, groups, grants, sessions and tokens, zones with their records and DNSSEC keys, DHCP scopes and leases, devices, blocking, and certificates. `history` is `history.db`, the statistics and, from phase 7, the query log; it can be large, so the web UI leaves it out unless asked. Each database is one consistent copy taken while the server runs, with zone, settings, and auth changes still waiting on a timer written first.
- A restore checks the upload before anything changes: at most 1 GiB, 10,000 entries, and 8 GiB unpacked, with no path outside the config folder. It refuses with 422 a file that holds none of the parts, a requested part the file doesn't hold (under `errors.parts`), and, under `errors.file`, a database that is damaged, isn't the one its name says, or has a migration this build doesn't know. A backup from an older Porter is taken, and the start that swaps it in migrates it.
- A restore replaces nothing the running server is using. It stages the checked files in `restore-staged/` in the config folder and answers, and about 2 seconds later the whole service stops and starts again, which interrupts DNS for a few seconds. The start swaps each staged file in before opening it and keeps what it replaced beside it as `porter.db.before-restore` or `history.db.before-restore`, written over by the next restore of that part. `DnsServerApp` does the restart itself. A second restore before the restart replaces the first.
- Restoring `porter` needs a web UI session, since it replaces every user, session, and token with the file's. The caller's own session survives only if the backup holds it, so they sign in again as a user the backup has. When nobody knows such a user, a `resetadmin.config` in the config folder resets the admin password at the next start.

## Pages

| Page | Endpoints | Phase |
|---|---|---|
| Sign in | `/auth/*` | 4 |
| Shell: rail, top bar, palette, user menu, toasts | `/system`, `/me`, `/events` (notices), `/blocking/pause`; the palette searches `/devices` and `/zones` and calls `/blocking/rules`, `/blocking/lists/update`, `/cache/flush` | 4; pause in 6 |
| Overview | `/stats`, `/stats/top`, `/events` (queries), `POST /blocking/rules` | 7 |
| Queries | `/queries`, `/queries/counts`, `/queries/export`, `/queries/domains` and its export for the By domain view, `/stats/domains/{name}`, `/cache`, `/blocking/rules`, `/events` | 7 |
| Clients | `/devices`, `/blocking/groups`, `PATCH /devices/{id}` | 5; counts in 7 |
| Device | `/devices/{id}`, its pause, `/stats?device=`, `/stats/top?device=`, `/queries?device=`, `/dhcp/scopes/{name}/reservations`, `/blocking/rules` | 5; pause in 6; charts in 7 |
| DHCP | `/dhcp/*` | 5 |
| Blocking | `/blocking/*` | 6 |
| Zones | `/zones/*`, with TSIG key names from `/zones/{name}/options` (and from `/settings/tsig-keys` when making a secondary zone, falling back to another zone's options), and the caller's grants on a zone from `/zones/{name}/permissions` to know which controls to turn off | 4 |
| Look up | `/lookup`, `/cache` | 4 |
| System | `/sessions`, with `/tokens` for token use in the session table, `/me`, `/logs`, `/system` | 4 |
| Users and permissions, not in the mockup | `/users`, `/groups`, `/permissions`, `/zones/{name}/permissions`; `/settings/sign-in` to learn whether the group map owns Keycloak users' groups, and `/zones` for zone name suggestions. Its Tokens tab calls `/tokens` and shows to everyone, so a user without `administration: view` sees the page with that tab alone, listing their own tokens. | 4 |
| Settings | `/settings/*`, `/backup` | 4; Logging in 7; Forwarders in 8 |

The web UI shows a page or control only when `/me` grants the flag it needs.

## Mockup and plan differences

- **Phase order.** The Clients and device pages (phase 5) show query counts, blocked share, and charts that phase 7 provides, and the shell's pause control (phase 4) needs phase 6's pause, since upstream's pause didn't cover AdvancedBlockingApp. Each part was left empty until its phase landed. Phases 6 and 7 have, so the counts and the pause are in, and only the device page's own charts are still missing.
- **Tokens.** The System page says "A token acts as the person who made it", but PLAN.md's decisions give each token its own permission set, capped at its maker's current permissions. The API follows the plan, so the token sheet's single Access menu becomes a picker of sections and flags.
- **Sign-in group map.** The Sign-in section's "Group access" maps each Keycloak group to an Access choice. The API maps each Keycloak group to a local group, as upstream does, and permissions come from that group's grants.
- **Signing up.** The Sign-in section says that with sign-up off, "an admin adds each person before they can sign in". The engine can't do that: it keys a Keycloak user by Keycloak's subject ID, which it learns only at first sign-in, so `POST /users` makes local users only.
- **Rule precedence.** The Blocking page says "An allowed domain is never blocked, for the devices it applies to." A device or group block beats an allow at a wider scope, so the line needs rewording.
- **Query log domain filter.** The mockup matches any part of a name. The API matches a name and its subdomains, so `doubleclick` alone finds nothing.
- **"My blocked domains" list.** The Blocking page lists it in the group matrix as if it were a downloaded list. A rule is scoped to everyone, a group, or a device, so the API has no such list, and the matrix loses that row.
- **In the mockup, not the plan:** device vendor (settled decision 7); the forwarder that answered a query; answer codes compared with the previous period; "Never block for these addresses" and the list update interval on the Blocking page; the cache browser; CSV export of queries; a 1-year Overview range. The API includes all of them. Vendor needs data the engine doesn't keep.
- **Queries page.** The mockup filters domains by any text in the name; the API matches a name and its subdomains, so the page's filter does too. In the mockup, A on a query that wasn't blocked allows its name for everyone; the page's A only allows a blocked one, since the detail offers no allow for the rest. The detail's "Allow for the device's group" isn't offered, only the device and everyone. A cached query's detail doesn't say when the record expires, since the log doesn't keep that.
- **Overview.** The mockup's Custom range isn't built: the ranges are 1h, 24h, 7d, 30d, and 1y, charted in 15-minute, hourly, and daily buckets; the daily ones are the server's days, asked for with `days`. The counts read again every minute, and the feed of new queries needs `logs: view`.
- **Device page.** The mockup's per-device charts and query list aren't on the page yet. The device's queries are one click away on the Queries page, and `/stats?device=` serves the counts.
- **Server log level filter.** The System page's server log has an "Errors and warnings only" switch. The server's log lines carry no level, so the API and the page leave the filter out until the log records one.
- **Local admin on the System page.** The mockup's Access tab has a Local admin panel with password and two-factor buttons. The page leaves it out: the account menu changes your own password and two-factor sign-in, and the Users and permissions page manages everyone else's.
- **Zone types.** The plan keeps primary, secondary, and stub zones. The mockup also has forwarder zones and convert-to-forwarder, and phase 8 covers conditional forwarding, so the API keeps them. Catalog and secondary-forwarder zones appear nowhere in the mockup and the API leaves them out.
- **Users and permissions.** The mockup has no page for local users, groups, section grants, or per-zone grants. The web UI's Users and permissions page covers the endpoints under [Users and permissions](#users-and-permissions).
- **Vendor registry.** No mockup page shows the registry's status or refresh. They stay API-only, like low-level tuning.
- **Which devices the Clients page lists.** The mockup lists "every device that asked this server something in the last 7 days", named from DHCP leases until renamed. The API also lists a device the ARP table or a DHCP lease shows that hasn't queried Porter, seen when it first appeared or took its lease, and names a device from reverse DNS when it has no lease name, as the plan says.
- **Recursion access.** The Overview explains Refused answers as "Outside the recursion list", and the mockup's Recursion section chooses between anyone, private networks, these networks, and nobody without a field for the networks. The API carries the choice as `allow` and the list as `allowedFrom`, and the page shows the list when "These networks" is picked.
- **Rate limiting.** The mockup has one queries-per-minute limit per device and a truncate-or-drop choice. The engine limits per address block, with separate UDP and TCP limits and a share of over-limit UDP answers to truncate, and the API and the page carry that model: a list of limits, the sample window, and the truncation percentage. A /32 and a /128 limit are per device, since each device has its own address.
- **Settings layout.** The mockup scrolls through every section, with the list highlighting the one in view. The page shows one section at a time, picked by the path (`/settings/recursion`), so a section can be bookmarked; edits stay in a section while another is shown, and the list marks sections with unsaved changes. Sections a later phase builds are listed and say so.
- **Low-level tuning.** The mockup ends with a note that the low-level settings stay settable through the API. `/settings/tuning` isn't built yet, so the page leaves the note out.
- **Encrypted DNS options.** The mockup's PROXY protocol switch covers UDP and TCP; the engine switches each on its own, so the API has both, and the page's one switch sets both. The mockup shows each protocol's port in its description; the ports are API-only.
- **TSIG secrets.** The mockup shows a secret field in each key row. Secrets are write-only, so a row's field is empty unless a new secret is pasted, and a secret Porter makes is shown once, after the save that made it.
- **Look up "as a LAN device".** The mockup doesn't say which device. The API asks as the caller's own address, since `device` isn't built.
- **Look up servers and options.** The mockup offers the router (192.168.1.1) as a preset; the page leaves it out, since the address is the house's, and "Another server" covers it. The mockup's "Validate DNSSEC" starts checked; the page starts it unchecked, so a bookmarked URL without `dnssec` means what it says, and it turns the box off for another server over HTTPS, which Porter can't validate. The mockup's type picker is a fixed list; the page takes any type, with the common ones suggested.
- **Cache flush.** The mockup flushes on a second click of the button. Boss settled on a confirm dialog instead, as for the other actions without an Undo. Removing one name from the cache asks nothing, since the server fetches it again on the next query.
- **Look up actions.** The mockup's answer has "Queries for this name", "Check block lists", and "Add to a zone". The page has the first two, beside "Show in the cache", each for a user who may view that page. Adding to a zone belongs to the Zones editor, so the page leaves it out.
- **Undo toasts** on zone delete and lease release can't be honored by an inverse call, so those actions get a confirm step instead (see [Undo](#undo)).
- **Zones layout.** The mockup puts options and signing in sheets and the rest in DNSSEC and More menus. The page gives each zone tabs (Records, Options, DNSSEC, Zone file) picked by the path (`/zones/home.arpa/dnssec`), with clone, convert, export, access, and delete as buttons beside the zone's name. The record filter, type, page cursor, and open record live in the query (`name`, `type`, `dnssec`, `cursor`, `record`).
- **Zones record list.** The mockup filters records by any text and sorts by column. The API filters by one exact name and by type and pages in canonical order, so the page does the same.
- **Zones bulk delete and import.** The mockup's zone list has a select mode with bulk delete, and the page head has "Import a zone file". The page deletes one zone at a time, with a confirm. A new primary zone can start from pasted zone file text, and the Zone file tab imports into an existing zone.
- **Record delete.** The mockup undoes a deleted record from a toast. Boss settled that destructive actions confirm, so the page asks first and shows no Undo.
- **Zone access.** The mockup has no per-zone access view. The zone's Access button opens the Users page's zone access tab, which needs `administration: view`; without it the button is off and says why.
- **Web UI certificate.** The mockup offers "Same as encrypted DNS" beside a file and self-signed. The engine keeps one certificate file for the web UI and another for DNS and can't link them, so the API and the page offer a file or self-signed, and the DNS certificate's path can be entered as the file. The mockup has no switch for HTTPS itself; the engine can serve the web UI over plain HTTP alone, so the API and the page have `https`. The page adds the frame-ancestors list, which the mockup leaves out.
- **Sign-in idle timeout.** The mockup picks from 1 hour, 8 hours, or 7 days; the page takes any number of minutes in the range the API allows.
- **Backup parts.** The mockup's backup lists settings, zones, DHCP, block lists, charts, and query history as parts to pick. A backup is the database files, so the page offers two: everything Porter keeps, and charts and history. It locks any part whose own section the user lacks the flag for.
- **Nightly backup status.** The Backup section reports a nightly backup to web-backup. That job runs outside Porter, and no endpoint knows about it.
- **Spelling in web UI URLs.** The mockup's query strings use PascalCase (`rcode=NoError`, `proto=Udp`); the API uses lowerCamel, and the web UI maps between them.
- **DHCP scope switch.** The mockup's scope sheet has "Hand out addresses from this scope" beside the other fields, under one Save. Turning a scope on binds port 67 and can fail on its own, so the API does it only through `PATCH { enabled }`, and a `PUT` ignores `enabled`. A new scope starts off.
- **DHCP lease length.** The mockup enters days, hours, and minutes. The API carries `leaseSeconds`, which must be whole minutes, as the engine keeps no seconds.
- **DHCP scope delete.** The mockup undoes a deleted scope from a toast. Boss settled that destructive actions confirm, and posting the scope's `GET` body back wouldn't restore the leases the delete released, so the page asks first and shows no Undo.
- **Declined addresses.** The mockup doesn't show the addresses clients declined. The API lists them per scope and can return one to the pool early.
