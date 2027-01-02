# Companion API — local development increment

Not enabled in production yet. GDB has no screen for these sessions. Full account
copies include them but not device permissions (see **Backup limitation**).

The whole route group and Companion authentication scheme are **disabled by
default**. Only isolated development fixtures should explicitly set
`Companion:Enabled=true` (environment configuration: `Companion__Enabled=true`).
With the flag absent or not `true`, all paths under `/api/integrations/companion`
return 404 before authentication or issuance, including for previously issued
credentials. Disabling does not delete or revoke stored grants.

The JSON endpoints below are under `/api/integrations/companion/v1`. They are a
project-specific API contract for an authorization-code + PKCE flow, not a claim
of a complete interoperable OAuth server. The web consent page displays
the requested device name and exact permissions, and sends an authenticated web
JWT only after the user acts. It never puts that JWT in the redirect.

- `POST authorize` (web JWT): `clientId: "gdb-companion"`, `redirectUri`,
  `state`, `codeChallenge`, `codeChallengeMethod: "S256"`, `scope`,
  `deviceName`, `approved`. Approval must be explicit (`approved` defaults false).
  Valid requests return `{ redirectUrl }`; a denial has `error=access_denied`
  and state, an approval has a single-use `code` and state. Invalid requests
  receive 400 without a redirect. Up to 20 unexpired pending/active grants per
  account; the separate IP-based Companion limit is 60 requests/minute.
- The only callback is `http://127.0.0.1:{port}/oauth/callback`, with an explicit
  numeric port 1–65535. The desktop client must bind an OS-assigned ephemeral port
  before requesting authorization, use a fresh unpredictable state and PKCE
  verifier, verify state before sending the code, and close its listener.
- `POST token` (anonymous), two grants. Every failure is `400 { "error": "invalid_grant" }`
  with no further detail:
  - `grantType: "authorization_code"`, `clientId`, the exact original
    `redirectUri`, `code`, `codeVerifier`. The code expires after five minutes.
  - `grantType: "refresh_token"`, `clientId`, `deviceId`, `refreshToken`.

  Both return `{ tokenType, accessToken, expiresIn: 900, refreshToken, scope,
  deviceId, catalogId }`. See **How long a connection lasts**.
- `GET devices` and `DELETE devices/{id}` require a web JWT and are scoped to
  its account. The listing contains issued devices, including revoked and
  expired entries, with `lastUsedAt`, `expiresAt` (365 days after last use) and
  `revokedAt`; deleting marks one grant revoked. Non-owned IDs return 404.
- `GET me` accepts only a Companion bearer and returns its `deviceId` and
  `scope`. It is a fixture-level connection check, not a data endpoint.
- `DELETE me` accepts only a Companion bearer and revokes its own grant.
  Once revoked, neither its bearer nor its refresh token works again; requests
  already in flight may finish.
- `GET catalog` accepts only a Companion bearer with `catalog.match.read` and
  returns `{ catalogId, games: [{ id, name, platform, steamAppId }] }` with the
  games of its account. `platform` and `steamAppId` are absent when unknown.
- `POST sessions/batch` accepts only a Companion bearer with `sessions.write`;
  see the exact write-only contract below.
- `POST games` requires `games.create`. Send exactly `{ catalogId, requestId,
  name, steamAppId }`, including a null `steamAppId` when unknown. `requestId`
  is a nonempty client GUID reused on retry; `name` is 1–200 characters after
  trimming, without control characters; a Steam ID must be a positive 32-bit
  integer. Unknown or repeated properties are rejected.
  Returns `{ id, name, platform, steamAppId, created }` (null fields may be
  absent). An owned Steam ID match wins; otherwise exactly one compatible
  case-insensitive trimmed name match is reused without modification.
  Newly created games are queued for background metadata autofill of empty fields.
  Invalid input or a rejected creation returns `400 invalid_game`, a different
  catalog returns `409 catalog_changed`, and authentication or scope failures
  return `401` or `403`.

The allowed scope strings are `sessions.write`, `sessions.read`,
`catalog.match.read`, and `games.create`, independently requested and space-separated.
The client requests `sessions.write catalog.match.read games.create`. They are
used for session upload, a future backup restore (not implemented) and the
minimal game-matching catalogue respectively. None is a general account export.
Future endpoints must explicitly require their own scope and derive ownership from
the Companion principal, not from a submitted user ID.

## How long a connection lasts

A device stays connected for 365 days after its last use, and each use starts the
year again. It ends earlier only when the user removes it in GDB or disconnects
it from the PC. The access token lasts 15 minutes; the PC renews it on its own.

Each refresh token always produces the same replacement, even if a response is
lost or requests arrive together. The client must store the replacement before
using the new access token. The previous refresh token remains accepted until
two minutes after an access token from the renewal is first used. After that,
using it revokes the device; using an older token also revokes it immediately.
Only token hashes and a separate per-device renewal key are stored.

`catalogId` identifies the account's library. Game ids mean nothing outside it, so
a client that sees another `catalogId` must match its games again.

## Minimal session batch (preview; not a portable backup)

`POST /api/integrations/companion/v1/sessions/batch` takes a JSON object with
only `catalogId` and `sessions`: an array of 1–200 records, with a maximum HTTP
body of 131,072 bytes. Each record permits only:

```json
{
  "sessionId": "00000000-0000-4000-8000-000000000001",
  "source": "steam",
  "sourceGameId": "123",
  "name": "Synthetic game",
  "startUtc": "2025-01-01T10:00:00Z",
  "endUtc": "2025-01-01T10:30:00Z",
  "durationSeconds": 1800,
  "gameId": 42
}
```

`name` may be omitted or null; the other fields are required, including
`endUtc` (null for an open record) and `gameId` (null when no game applies).
Unknown, repeated or differently cased
properties are rejected at every level. User and grant come only from the
authenticated principal and the grant is rechecked in the write transaction.
They must not be supplied in JSON.

The sources are `steam`, `steam-shortcut` and `playnite`. Steam IDs are
nonzero canonical unsigned decimal values, up to 20 digits and within UInt64;
Playnite IDs are nonempty lowercase canonical GUIDs. `name` is at most 256
characters, nonblank and has no controls, `/` or `\`; omit it if a legitimate
title contains a slash. No path, source key, mapping, sleep evidence or
credential fields are accepted. Timestamps must be UTC whole seconds in exactly
`yyyy-MM-ddTHH:mm:ssZ` form, from 1970 through one day ahead of server UTC.
End must be at or after start and at most 366 days later. Duration is an
integer from zero through 366 days, no longer than the elapsed interval;
an open record must have duration zero.

The unique key is account plus client session UUID, independent of grant. All
rows are validated and saved in one transaction. Duplicate UUIDs inside a
batch are invalid. Identity is account, UUID, source, source-game ID and start;
changing it is a conflict. `gameId` is always the latest choice: sending another
one moves the session, null unlinks it, and both count as `updated`. Deleting a
game in GDB keeps its sessions without a game.

A batch is saved whole or not at all. These `409` answers are checked in order:

- `{ "error": "catalog_changed" }`: `catalogId` is not this account's.
- `{ "error": "unknown_games", "gameIds": [...] }`: ids that are not games of
  this account, without saying whether they exist elsewhere.
- `{ "error": "session_conflict", "sessionIds": [...] }`: every conflicting record.

Name
is presentation: the first non-null valid name is retained; later names never
erase or overwrite it. An open record can be completed and a later end can
extend a closed record. Replayed open or earlier-end snapshots never clear or
shorten it. At the same end, a different duration is a conflict. An extension
uses the incoming raw duration; the server does not deduct suspension evidence.
A malformed batch is `400 invalid_batch`; an oversized
known body is `413`; unauthenticated/insufficient permission is `401`/`403`.
Database contention can return `503`; retry the same batch, not a modified one.
Success is `{ "added": n, "completed": n, "unchanged": n, "updated": n }`.
`completed` counts records whose end was first supplied or extended;
`updated` counts the other changes: another game, or a missing name filled in.

**Backup limitation:** full account CSV copies include these session records and
restore their game links to the destination account. They do not include device
permissions or credentials: a PC must connect again on another server. They are
not the complete Companion portable archive: source keys, equivalences, sleep
evidence and other archive state are absent.

Codes, initial refresh tokens and access tokens are random; only token hashes are persisted.

The `AddCompanion` migration runs when the API starts even if Companion is disabled.
It adds only the three empty tables `companion_account`, `companion_grant` and
`companion_session`, without changing existing tables. Before deploying this version,
agree and rehearse a consistent backup and rollback. Rolling it back deletes all devices
and the sessions they sent. Account CSV copies intentionally exclude device grants and
credential hashes, like Household credentials; devices need fresh authorization
when restoring into a different database.
