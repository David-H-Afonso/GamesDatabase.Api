# Games Database API — Frontend integration

**Contract version**:3.0 (additive to the multi-user API)

**Updated**: November 26, 2026

**Base URL**: `https://localhost:7245` (Development)

### Collection experience

The API targets .NET10 LTS, Microsoft/EF10.0.15 and SkiaSharp4.157.0.
See [runtime/image compatibility](RUNTIME_NET10.md) for GIF/cache/limits.

The additive Home, Unicode search, guided playlist preview, statistics,
personal GOTY, developer, backup and migration contracts are documented in
[Collection experience](COLLECTION_EXPERIENCE.md). The older examples below are
historical where explicitly marked. Current web APIs require a bearer session;
an `X-User-Id` header is **not** an authentication bypass. New onboarding, daily/
random discovery and signed metadata review contracts are in
[Guided library](GUIDED_LIBRARY.md).

Current3.0 also adds exact displayed-ID random scope, UTC view-use timestamps,
positive-manual replacement/addition with zero returning to Steam, and optional
retry-safe creation UUIDs. See the linked contracts; older manual-zero-override
descriptions are superseded. Nullable GET properties may be omitted by the normal
`WhenWritingNull` serialization policy; omitted manual time is automatic too.
View summaries/details now always expose nullable `pinnedSlot` for capability
detection. The additive authenticated pin route, retained/localized tutorial views,
and optional CSV preference fields are specified in [Guided library](GUIDED_LIBRARY.md).
Review-version2 Steam date references, timezone handling, exact save receipts,
stable personal dates and concurrent import settings are specified in
[Reviewed Steam dates](STEAM_DATES.md). Opening a detail never silently sets dates.
Attributed critic review (`includeCritic`, `reviewVersion: 2`), actual provider/scope,
fresh Replace, no-op receipts, automatic-batch boundaries and v1/rollback protection
are specified in [Metadata review v2](METADATA_REVIEW.md) /
[Español](METADATA_REVIEW.es.md). They are separate from the Steam date-review contract.

### November 2026: Steam achievement sets

See [Steam achievement sets](STEAM_ACHIEVEMENT_SETS.md) for the current additive
Steam progress contract, completion policy, migration safeguards and rollback.
`fullCompletion=true` now includes completed sets and preserved completion;
`allAchievements=true` is the separate strict 100% filter. The existing achievements
array endpoint remains compatible.

Bulk sync UI now starts `POST /api/steam/sync/jobs` (202) and observes owned job
status via `GET /api/steam/sync/jobs/current` and `/api/steam/sync/jobs/{id}`.
Do not use the legacy synchronous `/api/steam/sync` for long interactive library
updates. Each game is committed independently; see the linked guide for lifecycle,
partial results, retry bounds and restart semantics. This fix needs no new migration.

Sync diagnostics separate `failedGames`, `warningCount` and `infoCount`; normal
missing player progress, unreleased apps and confirmed empty schemas are not
failures. Job snapshots include bounded per-game `issues` and full `reasonCounts`.
The progress route exposes informational `notice` separately from `lastError`,
preserving cached progress when no current user snapshot is available.

### December 2026: Steam Replay

`GET /api/steam/replays` returns the yearly summaries kept for the user, newest first:
`{ year, fetchedAt, replay, gameIds }`, where `gameIds` maps the AppIDs that are in the
library to their GDB game (one without an AppID is found by its title). `POST /api/steam/replays/import` asks Steam for every
published year since 2022 (each one appears in December) and answers
`[{ year, status }]`: `saved`, `notShared`, `failed` or `blocked`. Steam only gives the
years that the user shares as public, without a key or a session. A year that Steam does
not give keeps what was saved. `400 steamNotLinked` when there is no linked profile.
The full account copy includes the Replays.

### December 2026: Steam wishlist (local implementation)

Wishlist records are separate from owned GDB games. Both endpoints require the
normal authenticated bearer session and are scoped to the current user:

- `GET /api/steam/wishlist` returns active rows ordered by imported position.
- `POST /api/steam/wishlist/import-from-steam` reads the linked profile's
  `wishlistdata` pages from Steam. It follows at most 40 pages and accepts only
  JSON object pages; an empty object after a nonempty page is the terminal-page
  signal. An empty first page is ambiguous and never removes saved entries. The response
  includes `readStatus` (`complete`, `partial`, `blocked`, `unknown`, or `failed`) and
  `pagesRead`. Partial results are merged without removing missing rows; failed
  reads with no items leave saved data untouched. Steam must expose wishlist data
  to the server for this route to work; it does not use browser cookies or VPN.
  If the legacy route redirects or is absent, the API tries `IWishlistService`
  and resolves names in batches via `IStoreBrowseService`. Incomplete resolution
  does not reconcile old entries.
  Steam keeps listing some games that the user already has, free ones above all, so
  the import also reads the Steam library and sets `ownedAt` on them (`owned` counts
  the new ones). A private library changes nothing.
- `POST /api/steam/wishlist/artwork` finds the header art of the rows that have none
  yet and returns `{ "<appId>": "<url>" }`. An empty address means that Steam has none.
- `PUT /api/steam/wishlist/{appId}/owned` with `{ "owned": true }` marks one by hand.
  Whole-list analyses skip the games marked as owned.
- `PUT /api/steam/wishlist/{appId}/decision` saves the recommendation chosen by hand
  together with the prices it was chosen at; `{ "action": null }` goes back to the
  automatic one. The web keeps it until Steam's price drops, the key drops 5 % or more,
  or the alternative becomes available or unavailable; a failed read never ends it.
- `POST /api/steam/wishlist/import` accepts `{ "complete": false, "source":
  "steam-browser", "items": [{ "appId": 620, "name": "Portal 2", "position": 0 }] }`.

File imports accept `steam-browser` or `steam-extension`; at most 2,000 unique
positive AppIDs are accepted. The owner must have a linked Steam account. Repeated
imports update the existing `(user, AppID)` record. `complete=false` upserts only
the submitted items and never marks other items removed. Only a source-confirmed
`complete=true` import reconciles absent items as removed, transactionally. A failed
source read must never be reported as complete. Import does not create games in the
owned library. The Admin Steam panel currently imports/exports this JSON and shows
the separate wishlist list. `GET /api/steam/wishlist/prices?country=ES` returns the
latest snapshot per active wishlist item. Amounts are stored in Steam's currency minor units; clients
must use the currency's fraction digits when formatting. `unknown` is returned when
Steam does not yield structured app data and must not be interpreted as “not on sale.”

`POST /api/steam/wishlist/analysis-jobs` accepts `{ "clientRequestId": "<guid>",
"country": "ES" }` and returns `202` with the durable job snapshot. The job freezes
the current active AppIDs, is idempotent by `(user, clientRequestId)`, and permits
one active job per user with a bounded global queue. `GET /api/steam/wishlist/analysis-jobs/current`
or `GET /api/steam/wishlist/analysis-jobs/{id}` reports progress; `DELETE` on the
job route requests cancellation. A persisted gate throttles Steam Store work across
worker instances to at most one lookup per second. Retries are bounded (three
attempts) with backoff; exhausted or missing provider data remains `unknown`, not
a fabricated negative. The worker resumes persisted requested work after restart.
No recurring refresh is scheduled.

Set `browserSources: true` when starting an analysis to include AllKeyShop and
configured server-side modules. `GET /api/steam/wishlist/sources` lists module metadata and
`GET /api/steam/wishlist/link-schemes` lists the allowed link schemes (always includes `https`;
other schemes come from `Wishlist:Links:AllowedSchemes`). Module `Links` outside that list are
omitted, and imports only restore `https` links.
After Steam work the job enters `waitingBrowser` for AllKeyShop; `DELETE` then gives up
only the remaining browser checks and ends it `completedPartial`. The owner can call
`POST /api/steam/wishlist/analysis-jobs/{id}/browser/pair` for a seven-day,
job-bound credential. The browser sends that credential in `X-DealForge-Token`
to `POST .../browser/claim` and `POST .../browser/report`. Claims are serial
with a two-minute lease, and report writes require its current ID. Failed
probes skip only that provider, and unknown results do not assert absence.
With `GGDEALS_API_KEY` set, a job first reads gg.deals by Steam AppID, a hundred
games per request, and each item and observation exposes `keyPrices`: cheapest key
shop and official store, now and ever. A failed read leaves the earlier prices with
their date and never stops the job. Every page that shows them must link to gg.deals.

Job items expose per-provider results, including the last valid observation
carried forward for the same market. A job with unresolved source observations
ends `completedPartial`. No new schema is needed beyond the existing wishlist
migrations; browser state is stored in the frozen job JSON.

### November 2026: draft artwork candidates

`GET /api/steam/app/{appId}/artwork` requires the normal authenticated web bearer
session. `appId` is a positive 32-bit integer. This explicit editor read returns:

```json
{
  "logoUrl": "https://shared.akamai.steamstatic.com/community_assets/images/apps/100/resolved-hash.jpg",
  "heroUrl": "https://shared.akamai.steamstatic.com/store_item_assets/steam/apps/100/resolved-content-hash/capsule_616x353_2x.jpg",
  "coverUrl": null,
  "heroOptions": [
    { "kind": "store", "url": "https://shared.akamai.steamstatic.com/store_item_assets/steam/apps/100/resolved-content-hash/capsule_616x353_2x.jpg" },
    { "kind": "panorama", "url": "https://shared.akamai.steamstatic.com/store_item_assets/steam/apps/100/resolved-content-hash/library_hero_2x.jpg" }
  ]
}
```

URLs above illustrate the shape, not URLs to construct. Use the provider-returned
URLs verbatim, including modern content hashes/query strings. Each role is nullable;
a missing Cover is never substituted for Hero/Logo. Only HTTP(S), non-credentialed
candidates are returned. Statuses: 200 for at least one candidate, 400 with
`code: "invalidSteamAppId"` for a non-positive ID, 404 with
`code: "steamArtworkUnavailable"` when none is usable, and 401 without a web session.
Responses are non-cacheable (`Cache-Control: no-store`).

`SteamArtworkService` reuses public asset/icon resolution. Hero prefers the published
high-resolution store header or main capsule, then Steam Library landscape artwork,
ahead of the small store header. `heroOptions` is optional and present when both
store art and a distinct Library panorama are published. The 2× panorama may be
offered for explicit selection even when the standard Library banner is the default.
Single-game and batch metadata lookups use that same recommended `heroUrl`.
The optional `?role=logo` or `?role=cover` query compares verified larger artwork
for that role and exact game. The endpoint still returns the independent roles;
an unavailable upgrade keeps the published Steam result as a fallback.
An absent Hero can still fall back to fresh appdetails metadata without reading or
writing the persistent app cache.
Request cancellation reaches those HTTP calls. This endpoint does **not** update a
game, delete stored images, query/sync a player's data, alter dates/time/completion,
or require a schema migration.

The Front shows multiple Hero options with their decoded dimensions before changing
the draft, and validates the chosen image before setting it. The single-candidate
flow is still supported. Requests are single-flight; Logo permits at most three
attempts and Hero/Cover one. Closing/changing App ID cancels and ignores late results.
Only the ordinary owned `PUT /api/games/{id}` on explicit Save persists dirty fields.
An unchanged saved App ID leaves Steam cache intact; a different saved ID uses the
existing incompatible-cache invalidation. Cancel and failed lookups do not persist
the draft. The API test suite covers this contract and cache policy.

---

## 📑 Table of Contents

1. [Overview](#overview)
2. [Breaking Changes](#breaking-changes)
3. [Authentication](#authentication)
4. [User Management](#user-management)
5. [API Endpoints Reference](#api-endpoints-reference)
6. [Migration Guide](#migration-guide)
7. [Code Examples](#code-examples)
8. [Error Handling](#error-handling)

---

## 🎯 Overview

The API now implements **multi-user support** with **JWT-based authentication**. Each user has their own isolated database of games, platforms, statuses, and catalogs.

### Key Changes:

- ✅ JWT authentication required; user IDs in headers do not authenticate a caller
- ✅ Per-user data isolation (all games, platforms, etc. are scoped by user)
- ✅ Role-based access control (Admin vs Standard users)
- ✅ Default Admin user created automatically
- ✅ User management endpoints for admins

---

## ⚠️ Breaking Changes

### 1. Authentication Required

**Before**: All endpoints were publicly accessible  
**After**: All endpoints require user authentication

```javascript
// ❌ OLD - No authentication
fetch("/api/games");

// ✅ NEW - JWT authentication (recommended)
fetch("/api/games", {
  headers: {
    Authorization: `Bearer ${token}`,
  },
});

// X-User-Id alone is not supported authentication. Use a valid bearer session.
```

### 2. Data Scoping

All data is now **per-user**. Users only see their own:

- Games
- Platforms
- Statuses
- PlayWith options
- PlayedStatus options
- Views

### 3. Unique Constraints Changed

Unique constraints are now scoped by user:

**Before**: Platform names were globally unique  
**After**: Platform names are unique _per user_ (User 1 and User 2 can both have a platform named "Steam")

---

## 🔐 Authentication

### Default Admin Credentials

The system creates a default Admin user on first startup:

- **Username**: `Admin`
- **Password**: `null` (no password - leave the password field empty or send `null`)

### Login Flow

```javascript
// 1. Login to get JWT token
const loginResponse = await fetch("/api/users/login", {
  method: "POST",
  headers: {
    "Content-Type": "application/json",
  },
  body: JSON.stringify({
    username: "Admin",
    password: null, // Admin has no password by default
  }),
});

const { userId, username, role, token } = await loginResponse.json();

// 2. Store token in localStorage or sessionStorage
localStorage.setItem("authToken", token);
localStorage.setItem("userId", userId);
localStorage.setItem("userRole", role);

// 3. Use token in subsequent requests
const gamesResponse = await fetch("/api/games", {
  headers: {
    Authorization: `Bearer ${token}`,
    "Content-Type": "application/json",
  },
});
```

### Testing with Swagger

The API includes Swagger UI with JWT authentication support:

1. **Navigate to**: `https://localhost:7245/swagger`

2. **First, login to get a token**:

   - Expand the **`POST /api/users/login`** endpoint (this is the ONLY endpoint that doesn't require authentication)
   - Click **"Try it out"**
   - Enter the request body:
     ```json
     {
       "username": "Admin",
       "password": null
     }
     ```
   - Click **"Execute"**
   - Copy the `token` from the response (it's a long string starting with `eyJ...`)

3. **Authorize Swagger**:

   - Click the **"Authorize"** button (🔓 lock icon) at the top-right of the page
   - In the dialog, paste the token in the "Value" field
   - **Important**: Just paste the token directly - Swagger will automatically add "Bearer " prefix
   - Click **"Authorize"**
   - Click **"Close"**

4. **Now you can test all endpoints**:
   - The lock icon should now be closed (🔒)
   - All subsequent requests will automatically include the JWT token
   - Try the **`GET /api/users`** endpoint to verify it works

**Troubleshooting**:

- If you get `401 Unauthorized`, your token may have expired (tokens last 7 days)
- If you get `403 Forbidden`, your user doesn't have permission (e.g., trying to access admin-only endpoints)
- The default Admin user has no password - always use `null` for the password field when logging in

**Note**: The `/api/users/login` endpoint is marked with `[AllowAnonymous]` so it doesn't require authentication. All other endpoints require a valid JWT token.

### Token Expiration

- **Default expiration**: 7 days (10080 minutes)
- Token includes claims: `UserId`, `Username`, `Role` and the session it belongs to
- Sessions last one year from their last renewal. `GET /api/users/me/sessions` lists them, `DELETE /api/users/me/sessions/{id}` closes one and `DELETE /api/users/me/sessions` closes all the others. A closed session gets `401` on its next request
- Changing a password closes the other sessions of that account
- `username` in the login request accepts the username or the optional email
- Expired tokens will return `401 Unauthorized`

### Logout

```javascript
// Simply remove the token
localStorage.removeItem("authToken");
localStorage.removeItem("userId");
localStorage.removeItem("userRole");
```

---

## 👥 User Management

### User Roles

| Role         | Capabilities                                                                                                                |
| ------------ | --------------------------------------------------------------------------------------------------------------------------- |
| **Admin**    | • Create, edit, delete users<br>• Change any user's password<br>• Cannot demote the last admin<br>• Full access to own data |
| **Standard** | • Can only change own password<br>• Cannot manage other users<br>• Full access to own data                                  |

### Default User

The system creates a default **Admin** user on first run:

- **Username**: `Admin`
- **Password**: `null` (no password required)
- **Role**: `Admin`
- **IsDefault**: `true` (cannot be deleted)

---

## 📚 API Endpoints Reference

### 🔑 User Endpoints

#### POST `/api/users/login`

Authenticate a user and receive JWT token

**Request**:

```json
{
  "username": "Admin",
  "password": null
}
```

**Response** (200 OK):

```json
{
  "userId": 1,
  "username": "Admin",
  "role": "Admin",
  "token": "eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9..."
}
```

**Response** (401 Unauthorized):

```json
{
  "message": "Invalid username or password"
}
```

---

#### GET `/api/users`

Get all users (Admin only)

**Headers**: `Authorization: Bearer {token}`

**Response** (200 OK):

```json
[
  {
    "id": 1,
    "username": "Admin",
    "role": "Admin",
    "isDefault": true,
    "createdAt": "2025-10-02T23:54:02.6726034Z",
    "updatedAt": "2025-10-02T23:54:02.6726371Z"
  },
  {
    "id": 2,
    "username": "JohnDoe",
    "role": "Standard",
    "isDefault": false,
    "createdAt": "2025-10-02T23:55:15.1234567Z",
    "updatedAt": "2025-10-02T23:55:15.1234567Z"
  }
]
```

---

#### GET `/api/users/{id}`

Get a specific user (Admin or the user themselves)

**Headers**: `Authorization: Bearer {token}`

**Response** (200 OK):

```json
{
  "id": 1,
  "username": "Admin",
  "role": "Admin",
  "isDefault": true,
  "createdAt": "2025-10-02T23:54:02.6726034Z",
  "updatedAt": "2025-10-02T23:54:02.6726371Z"
}
```

---

#### POST `/api/users`

Create a new user (Admin only)

**Headers**: `Authorization: Bearer {token}`

**Request**:

```json
{
  "username": "JohnDoe",
  "password": "securePassword123", // Optional
  "role": "Standard" // "Admin" or "Standard"
}
```

**Response** (201 Created):

```json
{
  "id": 2,
  "username": "JohnDoe",
  "role": "Standard",
  "isDefault": false,
  "createdAt": "2025-10-02T23:55:15.1234567Z",
  "updatedAt": "2025-10-02T23:55:15.1234567Z"
}
```

**Notes**:

- When a user is created, default catalog data (platforms, statuses, etc.) is automatically seeded for them
- Password is optional (can be `null` or omitted)

---

#### PUT `/api/users/{id}`

Update a user. An admin can change any account; everyone else only their own, and
their `username` and `role` are ignored. Omitted fields keep their value.

**Headers**: `Authorization: Bearer {token}`

**Request**:

```json
{
  "username": "JohnDoeUpdated",
  "email": "john@example.com",
  "role": "Admin",
  "avatarUrl": "data:image/webp;base64,..."
}
```

`avatarUrl` is the profile photo: JPEG, PNG or WebP as a data URL of up to 200,000
characters. An empty value removes it, as with `email`. The sign-in response, the
list and the detail return it. It travels in the full library copy; restoring a copy
without a photo keeps the stored one.

**Response** (204 No Content)

**Errors**:

- `400 Bad Request`: Attempting to demote the last admin, blank username, invalid email or `Invalid avatar`
- `409 Conflict`: Username already exists

---

#### DELETE `/api/users/{id}`

Delete a user (Admin only)

**Headers**: `Authorization: Bearer {token}`

**Response** (204 No Content)

**Errors**:

- `400 Bad Request`: Attempting to delete the default admin
- `400 Bad Request`: Attempting to delete the last admin

**Notes**:

- Deleting a user cascades and **deletes all their data** (games, platforms, etc.)

---

#### POST `/api/users/{id}/password`

Change a user's password

**Headers**: `Authorization: Bearer {token}`

**Request**:

```json
{
  "newPassword": "newSecurePassword456"
}
```

**Response** (204 No Content)

**Permissions**:

- **Admin**: Can change any user's password
- **Standard**: Can only change their own password

---

### 🎮 Game Endpoints

All game endpoints now filter by the authenticated user automatically.

#### GET `/api/games`

Get all games for the current user

**Headers**: `Authorization: Bearer {token}`

**Query Parameters**:

- `page` (int): Page number (default: 1)
- `pageSize` (int): Items per page (default: 10)
- `search` (string): Search by name or comment
- `statusId` (int): Filter by status
- `platformId` (int): Filter by platform
- `playWithId` (int): Filter by play-with
- `playedStatusId` (int): Filter by played status
- `sortBy` (string): Sort field (name, grade, score, etc.)
- `sortDescending` (bool): Sort descending
- `playlistId` (int): Only the games of this playlist, together with the other filters. `sortBy=playlist` keeps the order of the list; 404 if it does not exist

**Response** (200 OK):

```json
{
  "data": [
    {
      "id": 1,
      "name": "The Legend of Zelda",
      "statusId": 1,
      "status": { "id": 1, "name": "Playing", "color": "#61afef" },
      "platformId": 9,
      "platform": { "id": 9, "name": "Nintendo Switch", "color": "#fe0016" },
      "grade": 10,
      "critic": 95,
      "score": 9.75,
      "playWithIds": [1],
      "playWiths": [{ "id": 1, "name": "Solo", "color": "#24c2b7" }],
      "playedStatusId": 4,
      "playedStatus": { "id": 4, "name": "Completed", "color": "#2ed42b" },
      "released": "2017-03-03",
      "started": "2017-03-05",
      "finished": "2017-04-15",
      "comment": "Amazing open-world experience",
      "createdAt": "2025-10-02T23:55:00Z",
      "updatedAt": "2025-10-02T23:55:00Z"
    }
  ],
  "totalCount": 50,
  "page": 1,
  "pageSize": 10
}
```

---

#### GET `/api/games/{id}`

Get a specific game (only if it belongs to the current user)

**Headers**: `Authorization: Bearer {token}`

**Response** (200 OK): Same structure as above  
**Response** (404 Not Found): Game doesn't exist or doesn't belong to user

---

#### POST `/api/games`

Create a new game for the current user

**Headers**: `Authorization: Bearer {token}`

**Request**:

```json
{
  "name": "The Legend of Zelda",
  "statusId": 1,
  "platformId": 9,
  "grade": 10,
  "critic": 95,
  "story": 40,
  "completion": 120,
  "playWithIds": [1],
  "playedStatusId": 4,
  "released": "2017-03-03",
  "started": "2017-03-05",
  "finished": "2017-04-15",
  "comment": "Amazing open-world experience",
  "logo": "https://example.com/logo.png",
  "cover": "https://example.com/cover.png"
}
```

**Response** (201 Created): Returns the created game

**Errors**:

- `400 Bad Request`: Invalid StatusId, PlatformId, PlayedStatusId, or PlayWithIds for current user

---

#### PUT `/api/games/{id}`

Update a game (only if it belongs to the current user)

**Headers**: `Authorization: Bearer {token}`

**Request**: Same structure as POST (all fields optional)

**Response** (204 No Content)  
**Response** (404 Not Found): Game doesn't exist or doesn't belong to user

---

#### PATCH `/api/games/bulk`

Changes the same fields in several games of the user, in one transaction, and writes the
history of each one. Body: `gameIds` plus any of `statusId`, `platformId`, `playedStatusId`,
`isCheaperByKey`, `favorite`, `grade` (0-100), `started`, `finished`, `released`
(`yyyy-MM-dd`), `developer`, `manualCompletion` (`none`, `completed`, `full`),
`comment` with `commentMode` (`replace` by default, `append` below the existing one) and
`playWithIds` with `playWithMode` (`replace` by default, `add`, `remove`).

A missing or null value leaves the field as it is. To empty fields, list them in `clear`:
`platformId`, `playedStatusId`, `playWithIds`, `isCheaperByKey`, `grade`, `started`,
`finished`, `released`, `developer`, `comment`. Setting and clearing the same field, or any invalid
value, answers 400 and changes no game. Response: `{ updatedCount, totalRequested }`.

#### DELETE `/api/games/{id}`

Delete a game (only if it belongs to the current user)

**Headers**: `Authorization: Bearer {token}`

**Response** (204 No Content)  
**Response** (404 Not Found): Game doesn't exist or doesn't belong to user

---

### 🎯 Catalog Endpoints

All catalog endpoints (Platforms, Statuses, PlayWith, PlayedStatus) follow the same pattern:

#### GET `/api/gameplatforms`

Get all platforms for the current user

**Headers**: `Authorization: Bearer {token}` or `X-User-Id: 1`

**Query Parameters**:

- `page`, `pageSize`, `search`, `isActive`, `sortBy`, `sortDescending`

**Response** (200 OK):

```json
{
  "data": [
    {
      "id": 1,
      "name": "Steam",
      "color": "#2a475e",
      "isActive": true,
      "sortOrder": 1
    }
  ],
  "totalCount": 9,
  "page": 1,
  "pageSize": 10
}
```

#### GET `/api/gameplatforms/active`

Get only active platforms for the current user

**Headers**: `Authorization: Bearer {token}` or `X-User-Id: 1`

**Response** (200 OK):

```json
[
  {
    "id": 1,
    "name": "Steam",
    "color": "#2a475e",
    "isActive": true,
    "sortOrder": 1
  },
  {
    "id": 2,
    "name": "Epic Games",
    "color": "#2F2D2E",
    "isActive": true,
    "sortOrder": 2
  }
]
```

#### POST `/api/gameplatforms`

Create a new platform for the current user

**Headers**: `Authorization: Bearer {token}` or `X-User-Id: 1`

**Request**:

```json
{
  "name": "Xbox Game Pass",
  "color": "#107C10",
  "isActive": true
}
```

**Response** (201 Created)

#### POST `/api/gameplatforms/reorder`

Reorder platforms for the current user

**Headers**: `Authorization: Bearer {token}` or `X-User-Id: 1`

**Request**:

```json
{
  "orderedIds": [3, 1, 2, 4, 5]
}
```

**Response** (204 No Content)

**Similar endpoints exist for**:

- `/api/gamestatus` - Game statuses
- `/api/gameplaywith` - Play-with options
- `/api/gameplayedstatus` - Played statuses

---

### 📊 Export/Import Endpoints

#### GET `/api/dataexport/full`

Export all data for the current user

**Headers**: `Authorization: Bearer {token}` or `X-User-Id: 1`

**Response**: CSV file download containing:

- All platforms
- All statuses
- All play-with options
- All played statuses
- All views
- All games

**CSV Format**:

```csv
Type,Name,Status,Platform,PlayWith,PlayedStatus,Released,Started,Finished,Score,Critic,Grade,Completion,Story,Comment,Logo,Cover,Color,IsActive,SortOrder,IsDefault,StatusType,Description,FiltersJson,SortingJson,IsPublic,CreatedBy
Platform,Steam,,,,,,,,,,,,,,#2a475e,true,1,,,,,,,,
Status,Playing,,,,,,,,,,,,,#61afef,true,3,true,Playing,,,,,,
Game,The Legend of Zelda,Playing,Nintendo Switch,Solo,Completed,2017-03-03,2017-03-05,2017-04-15,9.75,95,10,120,40,Amazing experience,https://...,https://...,,,,,,,,,,
```

#### POST `/api/dataexport/full`

Import data for the current user. Send the same file to `POST /api/dataexport/full/preview` first: it
writes nothing and answers the summary with a `confirmation`. Without that field the import answers
`400 confirmationRequired`; if the file or the library changed since, `409 importStateChanged`.

**Headers**: `Authorization: Bearer {token}` or `X-User-Id: 1`

**Request**: Form data with CSV file

```javascript
const formData = new FormData();
formData.append("csvFile", file);
formData.append("confirmation", preview.confirmation); // from /full/preview

await fetch("/api/dataexport/full", {
  method: "POST",
  headers: {
    Authorization: `Bearer ${token}`,
  },
  body: formData,
});
```

**Response** (200 OK):

```json
{
  "message": "Importación completa finalizada (modo MERGE)",
  "catalogs": {
    "platforms": { "imported": 2, "updated": 7 },
    "statuses": { "imported": 0, "updated": 6 },
    "playWiths": { "imported": 1, "updated": 2 },
    "playedStatuses": { "imported": 0, "updated": 5 }
  },
  "views": { "imported": 3, "updated": 1 },
  "games": { "imported": 45, "updated": 12 },
  "errors": null
}
```

**Notes**:

- Import mode is **MERGE**: existing items are updated, new items are created
- All imported data is assigned to the current user
- Special statuses (Playing, Not Fulfilled) are matched by `StatusType` + `IsDefault`, not by name

The import is all-or-nothing (`400 { "message", "errors" }` writes nothing) and
accepts up to 200 MB. A restored full copy also reports `replayTypes`, `replays`,
`playlists`, `history`, `achievements`, `wishlist` and `collectionPreferences`;
there `errors` lists warnings. See `COLLECTION_EXPERIENCE.md`.

#### Network backup jobs

- `POST /api/export/network-jobs` `{ "fullExport": true }` answers `202 { job }`; while
  one is active for the account it returns that same job.
- `GET /api/export/network-jobs/current` answers `{ job }` (`null` when there is none).
- `GET /api/export/network-jobs/{id}` and `POST /api/export/network-jobs/{id}/cancel`;
  another account's job is `404`.

`job`: `id`, `fullExport`, `state` (`queued`, `running`, `completed`, `failed`,
`cancelled`, `interrupted`), `cancelRequested`, dates, `totalGames`,
`processedGames`, `error` and `result { stats, failedImages }`. Each failed image has
`gameName`, `imageTypes`, `kind` (`game` or `playlist`), `id` and `reason`: `missing` (our
own address, without a file on the server) or `download` (its site did not give it). A job cut by a server
restart is `interrupted` and is never repeated on its own. `POST
/api/export/sync-to-network` stays as the synchronous route.

#### Data cleanup and duplicate analysis

- `GET /api/dataexport/analyze-folders`: reviews the signed-in account. `databaseDuplicates` has the repeated games, `missingGameFolders` the games without a folder and `folderReviews` the left over image folders of each game or playlist: `{ entityType, name, ownerId, current, folders }`, where `current` has the images shown now. Each folder says whether it is `repeated` (everything inside is also in the folder in use), whether it `canUse` its images without losing the current ones, its `images` (`same` when identical to the current one), `sizeBytes`, `fileCount`, `modifiedAt` and the `savedName` of its `info.json`. `storageAvailable` is false without image storage: only repeated games are reviewed.
- `DELETE /api/dataexport/orphan-folder`: deletes `{ "folderName": "...", "entityType": "Game" | "Playlist" }`. Use is checked again at that moment: addresses that open images of a repeated folder move to the one in use; any other folder in use answers 409 `folderInUse`, and 409 `syncAlreadyRunning` while a copy runs.
- `POST /api/dataexport/folders/use-images`: same body. The game or playlist takes the images of that spare folder, which keeps the previous ones, so repeating it undoes the change. It answers 409 `nothingToUse` when a current image has no saved copy and would be lost.
- `GET /api/dataexport/analyze-duplicate-games`: returns exact and fuzzy duplicate game candidates. Fuzzy matches catch one-character typos/transpositions such as `Beholder` vs `Beholderr` or `Final Fantasy` vs `Finla Fantasy`, while common sequel/version tokens are ignored where possible.
- `POST /api/dataexport/duplicate-games/dismiss`: persists a false-positive dismissal by game IDs, e.g. `{ "gameIds": [12, 45] }`.
- `DELETE /api/dataexport/duplicate-games/{id}`: deletes the selected duplicate game using the normal game delete flow.

#### Copy images for other accounts

From the server, without signing in as anyone, the same two actions of Administration
(copy everything and change the image address) for the given accounts:

```sh
docker exec -w /app gamesdatabase-api dotnet GamesDatabase.Api.dll copy-images https://your-host 2 3
```

An account whose copy fails keeps its addresses. A copy downloads for up to an hour and stops earlier only
when no site has answered for two minutes. ZIP exports keep their own limits of two minutes and 128 MB.

`GET /game-images/{path}` answers with WebP; `?original=true` returns the file as it is, for apps that preview links.

#### Legacy Data Import

The API automatically handles **legacy CSV exports** (from single-user version):

**How it works**:

1. CSV files without `UserId` column are supported
2. All imported data is automatically assigned to the **authenticated user**
3. If no authentication is provided, data is assigned to the **default Admin user** (UserId = 1)

**Example**:

```csv
Type,Name,Status,Platform,...
Platform,Steam,,,...
Game,The Legend of Zelda,Playing,Steam,...
```

When this legacy CSV is imported:

- If authenticated with JWT: data assigned to that user
- If using `X-User-Id: 5` header: data assigned to user 5
- If no authentication: data assigned to Admin (UserId = 1)

**Migration Strategy**:
For users migrating from single-user version:

1. Start the new multi-user API
2. Export data from old API (CSV)
3. Login to new API as Admin
4. Import the CSV - all data will be assigned to Admin user
5. Optionally create new users and redistribute games

---

## 🔄 Migration Guide

### Step 1: Update API Base URL (if needed)

```javascript
// config.js
export const API_BASE_URL = "https://localhost:7245/api";
```

### Step 2: Create API Helper with Authentication

```javascript
// api.js
class ApiService {
  constructor() {
    this.baseUrl = API_BASE_URL;
  }

  getHeaders() {
    const token = localStorage.getItem("authToken");
    return {
      "Content-Type": "application/json",
      ...(token && { Authorization: `Bearer ${token}` }),
    };
  }

  async get(endpoint, params = {}) {
    const queryString = new URLSearchParams(params).toString();
    const url = `${this.baseUrl}/${endpoint}${
      queryString ? `?${queryString}` : ""
    }`;

    const response = await fetch(url, {
      headers: this.getHeaders(),
    });

    if (response.status === 401) {
      // Token expired or invalid - redirect to login
      window.location.href = "/login";
      return;
    }

    if (!response.ok) {
      const error = await response.json();
      throw new Error(error.message || "API request failed");
    }

    return response.json();
  }

  async post(endpoint, data) {
    const response = await fetch(`${this.baseUrl}/${endpoint}`, {
      method: "POST",
      headers: this.getHeaders(),
      body: JSON.stringify(data),
    });

    if (response.status === 401) {
      window.location.href = "/login";
      return;
    }

    if (!response.ok) {
      const error = await response.json();
      throw new Error(error.message || "API request failed");
    }

    return response.status === 204 ? null : response.json();
  }

  async put(endpoint, data) {
    const response = await fetch(`${this.baseUrl}/${endpoint}`, {
      method: "PUT",
      headers: this.getHeaders(),
      body: JSON.stringify(data),
    });

    if (response.status === 401) {
      window.location.href = "/login";
      return;
    }

    if (!response.ok) {
      const error = await response.json();
      throw new Error(error.message || "API request failed");
    }

    return response.status === 204 ? null : response.json();
  }

  async delete(endpoint) {
    const response = await fetch(`${this.baseUrl}/${endpoint}`, {
      method: "DELETE",
      headers: this.getHeaders(),
    });

    if (response.status === 401) {
      window.location.href = "/login";
      return;
    }

    if (!response.ok) {
      const error = await response.json();
      throw new Error(error.message || "API request failed");
    }

    return null;
  }
}

export const api = new ApiService();
```

### Step 3: Create Login Component

```javascript
// LoginComponent.vue / LoginComponent.tsx
async function handleLogin(username, password) {
  try {
    const response = await fetch(`${API_BASE_URL}/users/login`, {
      method: "POST",
      headers: {
        "Content-Type": "application/json",
      },
      body: JSON.stringify({ username, password }),
    });

    if (!response.ok) {
      throw new Error("Invalid credentials");
    }

    const { userId, username: user, role, token } = await response.json();

    // Store authentication data
    localStorage.setItem("authToken", token);
    localStorage.setItem("userId", userId);
    localStorage.setItem("username", user);
    localStorage.setItem("userRole", role);

    // Redirect to main app
    window.location.href = "/";
  } catch (error) {
    console.error("Login failed:", error);
    alert("Login failed: " + error.message);
  }
}
```

### Step 4: Update Existing API Calls

```javascript
// Before (no authentication)
const games = await fetch("/api/games").then((r) => r.json());

// After (with authentication helper)
const games = await api.get("games");

// Before (direct POST)
await fetch("/api/games", {
  method: "POST",
  headers: { "Content-Type": "application/json" },
  body: JSON.stringify(gameData),
});

// After (with authentication helper)
await api.post("games", gameData);
```

### Step 5: Add Auth Guards (Vue/React/Angular)

```javascript
// Router guard example (Vue Router)
router.beforeEach((to, from, next) => {
  const token = localStorage.getItem("authToken");

  if (to.path !== "/login" && !token) {
    next("/login");
  } else if (to.path === "/login" && token) {
    next("/");
  } else {
    next();
  }
});
```

### Step 6: Add Admin-Only Features

```javascript
// Check if current user is admin
function isAdmin() {
  return localStorage.getItem("userRole") === "Admin";
}

// Show/hide admin features
if (isAdmin()) {
  // Show user management button
  document.getElementById("userManagement").style.display = "block";
}
```

---

## 💻 Code Examples

### Complete Login Example

```html
<!DOCTYPE html>
<html>
  <head>
    <title>Games Database - Login</title>
  </head>
  <body>
    <h1>Login</h1>
    <form id="loginForm">
      <input type="text" id="username" placeholder="Username" required />
      <input type="password" id="password" placeholder="Password (optional)" />
      <button type="submit">Login</button>
    </form>

    <script>
      document
        .getElementById("loginForm")
        .addEventListener("submit", async (e) => {
          e.preventDefault();

          const username = document.getElementById("username").value;
          const password = document.getElementById("password").value || null;

          try {
            const response = await fetch(
              "https://localhost:7245/api/users/login",
              {
                method: "POST",
                headers: { "Content-Type": "application/json" },
                body: JSON.stringify({ username, password }),
              }
            );

            if (!response.ok) {
              throw new Error("Invalid credentials");
            }

            const { userId, token, role } = await response.json();

            localStorage.setItem("authToken", token);
            localStorage.setItem("userId", userId);
            localStorage.setItem("userRole", role);

            window.location.href = "/dashboard.html";
          } catch (error) {
            alert("Login failed: " + error.message);
          }
        });
    </script>
  </body>
</html>
```

### Fetch Games with Authentication

```javascript
async function loadGames(page = 1, pageSize = 20) {
  const token = localStorage.getItem("authToken");

  const response = await fetch(
    `https://localhost:7245/api/games?page=${page}&pageSize=${pageSize}`,
    {
      headers: {
        Authorization: `Bearer ${token}`,
      },
    }
  );

  if (response.status === 401) {
    // Token expired or invalid
    localStorage.clear();
    window.location.href = "/login.html";
    return;
  }

  const { data, totalCount, page: currentPage } = await response.json();

  // Display games
  displayGames(data);
  displayPagination(totalCount, currentPage, pageSize);
}
```

### Create a Game

```javascript
async function createGame(gameData) {
  const token = localStorage.getItem("authToken");

  const response = await fetch("https://localhost:7245/api/games", {
    method: "POST",
    headers: {
      "Content-Type": "application/json",
      Authorization: `Bearer ${token}`,
    },
    body: JSON.stringify(gameData),
  });

  if (!response.ok) {
    const error = await response.json();
    throw new Error(error.message || "Failed to create game");
  }

  return response.json();
}

// Usage
try {
  const newGame = await createGame({
    name: "Elden Ring",
    statusId: 1,
    platformId: 1,
    grade: 10,
    critic: 96,
    playWithIds: [1],
    released: "2022-02-25",
  });
  console.log("Game created:", newGame);
} catch (error) {
  console.error("Error:", error.message);
}
```

### User Management (Admin Only)

```javascript
// List all users
async function getAllUsers() {
  const token = localStorage.getItem("authToken");

  const response = await fetch("https://localhost:7245/api/users", {
    headers: { Authorization: `Bearer ${token}` },
  });

  return response.json();
}

// Create a new user
async function createUser(username, password, role) {
  const token = localStorage.getItem("authToken");

  const response = await fetch("https://localhost:7245/api/users", {
    method: "POST",
    headers: {
      "Content-Type": "application/json",
      Authorization: `Bearer ${token}`,
    },
    body: JSON.stringify({ username, password, role }),
  });

  if (!response.ok) {
    const error = await response.json();
    throw new Error(error.message);
  }

  return response.json();
}

// Change password
async function changePassword(userId, newPassword) {
  const token = localStorage.getItem("authToken");

  const response = await fetch(
    `https://localhost:7245/api/users/${userId}/password`,
    {
      method: "POST",
      headers: {
        "Content-Type": "application/json",
        Authorization: `Bearer ${token}`,
      },
      body: JSON.stringify({ newPassword }),
    }
  );

  if (!response.ok) {
    const error = await response.json();
    throw new Error(error.message);
  }
}
```

---

## ⚠️ Error Handling

### Common HTTP Status Codes

| Code | Meaning               | Action                                             |
| ---- | --------------------- | -------------------------------------------------- |
| 200  | OK                    | Request successful                                 |
| 201  | Created               | Resource created successfully                      |
| 204  | No Content            | Request successful (no response body)              |
| 400  | Bad Request           | Invalid request data                               |
| 401  | Unauthorized          | Token expired or invalid - redirect to login       |
| 403  | Forbidden             | Insufficient permissions                           |
| 404  | Not Found             | Resource doesn't exist or doesn't belong to user   |
| 409  | Conflict              | Duplicate resource (e.g., username already exists) |
| 500  | Internal Server Error | Server error - contact support                     |

### Error Response Format

```json
{
  "message": "Error description",
  "details": "Additional error details (optional)"
}
```

### Recommended Error Handler

```javascript
async function handleApiRequest(requestFunction) {
  try {
    return await requestFunction();
  } catch (error) {
    if (error.status === 401) {
      // Unauthorized - redirect to login
      localStorage.clear();
      window.location.href = "/login";
      return;
    }

    if (error.status === 403) {
      // Forbidden - show permission error
      alert("You do not have permission to perform this action");
      return;
    }

    if (error.status === 404) {
      // Not found
      alert("Resource not found");
      return;
    }

    // Generic error
    alert("An error occurred: " + (error.message || "Unknown error"));
    console.error("API Error:", error);
  }
}
```

---

## 📝 Notes & Best Practices

### Security

1. **Never expose JWT tokens** in console logs or error messages
2. **Store tokens securely** in `localStorage` or `sessionStorage` (not in cookies for this API)
3. **Always use HTTPS** in production
4. **Implement token refresh** if needed (current expiration is 7 days)
5. **Change the JWT SecretKey** in production (`appsettings.Production.json`)

### Performance

1. **Cache catalog data** (platforms, statuses) - they rarely change
2. **Implement pagination** for game lists
3. **Use debouncing** for search inputs
4. **Consider lazy loading** for images (logos, covers)

### User Experience

1. **Show loading indicators** during API calls
2. **Handle offline scenarios** gracefully
3. **Provide clear error messages** to users
4. **Implement auto-save** for forms (with debouncing)
5. **Add confirmation dialogs** for destructive actions (delete user, delete game)

### Data Integrity

1. **Validate user IDs** from catalog items match current user (the API does this, but double-check in UI)
2. **Handle special statuses carefully** (Playing, Not Fulfilled) - they cannot be deleted
3. **Warn users before deleting users** - all their data will be permanently deleted
4. **Export data before major operations** as a backup

---

## 🚀 Quick Start Checklist

### Backend Testing (Swagger)

- [ ] Open Swagger UI at `https://localhost:7245/swagger`
- [ ] Test login with Admin user (username: "Admin", password: null)
- [ ] Authorize Swagger with the JWT token
- [ ] Test authenticated endpoints

### Frontend Development

- [ ] Update API base URL configuration
- [ ] Create API service helper with authentication
- [ ] Implement login page/component
- [ ] Add authentication guards to routes
- [ ] Update all existing API calls to use authentication
- [ ] Add logout functionality
- [ ] Implement user management UI (for admins)
- [ ] Add password change UI
- [ ] Test with multiple users
- [ ] Verify data isolation between users
- [ ] Handle 401 errors globally (redirect to login)
- [ ] Update error handling for new API responses
- [ ] Test import/export with new user-scoped data
- [ ] Test legacy CSV import (without UserId)
- [ ] Document new authentication flow for your team

---

## 🆘 Support

If you encounter issues:

1. **Test with Swagger first**: `https://localhost:7245/swagger`
   - Verify endpoints work correctly
   - Check request/response formats
   - Test authentication flow
2. Check browser console for errors
3. Verify JWT token is being sent correctly
4. Check network tab for API responses
5. Ensure database migrations have been applied
6. Verify the API is running on the correct port

**Common Issues**:

- **401 Unauthorized**: Token expired or missing - redirect to login
- **404 Not Found**: Resource doesn't belong to current user
- **409 Conflict**: Duplicate username or catalog item name
- **CORS errors**: Ensure your frontend origin is in `appsettings.json` CorsSettings
- **Swagger not loading**: Check that the API is running on `https://localhost:7245`
- **Can't authorize in Swagger**: Make sure to login first using `/api/users/login` endpoint to get a token

**Swagger Authentication Steps**:

1. Expand `POST /api/users/login` endpoint (this is the ONLY unauthenticated endpoint)
2. Click "Try it out"
3. Use credentials: `{ "username": "Admin", "password": null }`
4. Click "Execute"
5. Copy the `token` from the response
6. Click the "Authorize" button (🔓) at the top-right
7. Paste the token (Swagger adds "Bearer" automatically)
8. Click "Authorize" then "Close"
9. All subsequent requests will include the JWT token automatically

**Important**: All endpoints except `/api/users/login` require authentication. Without a valid JWT token, you'll receive `401 Unauthorized`.

---

## 📋 Summary

**Key Points**:

- 🔐 **Default credentials**: Username `Admin`, Password `null` (no password)
- 🌐 **Swagger UI**: Available at `https://localhost:7245/swagger` with JWT support
- 📂 **Legacy imports**: Old CSV files (without UserId) are automatically assigned to the authenticated user
- 🔄 **User isolation**: All data is completely isolated per user
- 👑 **Admin powers**: Create/edit/delete users, but cannot delete last admin or default admin
- 🎯 **Backward compatibility**: `X-User-Id` header supported as fallback authentication method

---

**Happy Coding! 🎮**
# Playlist planning: automatic membership and manual priorities

## Playlist groups

`POST /api/playlists/groups/reorder` accepts `{ orderedIds }`, containing every
group owned by the user exactly once. Optional ID `0` represents the virtual
ungrouped section; folder sort orders are persisted relative to this anchor so
its position survives being hidden when empty. Without `0`, ungrouped defaults
to the top. The front supports folder drag-and-drop and an explicit
selection mode for moving multiple playlists; the move controls are hidden
outside selection mode.

Playlist summaries/details expose nullable `groupId`. Groups belong to the
authenticated user: `GET/POST /api/playlists/groups`, `PUT/DELETE
/api/playlists/groups/{id}`. Save bodies contain `{ name }`; responses contain
`{ id, name, sortOrder }`. Names are unique case-insensitively per user.
`POST /api/playlists/{id}/move` accepts `{ groupId, orderedIds? }`: null means
ungrouped; an optional order must contain every playlist owned by the user once.
Moving and reordering commit together. Deleting a group ungroups its playlists;
it never removes their items or games. Group collapse preferences are local to
the browser/user. AddPlaylistGroups creates the group table and nullable FK.

## Selective import/export configuration validation

Selective import/export rejects explicit null global configurations, null
per-game configurations, null property overrides and null modes with HTTP 400.
Omitted configurations retain their defaults. Malformed `configJson` and a JSON
`null` import configuration also return 400 before processing any CSV rows.
Per-game import names match using `OrdinalIgnoreCase`; duplicate override names
differing only in casing are rejected as ambiguous. Unexpected failures are
logged server-side; public 500 responses and per-game errors contain no exception
details. Canonical property modes are `asStored` and `asImported`.

Playlists expose nullable `maxLength` in summaries, details, create/update and
JSON transfers. Null or omitted on creation means unlimited; positive integers
set capacity. On update omission preserves capacity and explicit null clears it.
Adding to a full list is rejected before any game/status write. Lowering capacity
never removes existing manual items. Automatic results are capped after ordering;
their existing `rules.limit` remains a separate result limit. Full CSV/backup
exports include `PlaylistMaxLength`; old CSVs preserve existing capacity.
New and migrated manual Focus lists default to four (no items are removed).

Automatic playlist `rules` additionally accept `groupByStatus` (default false),
`statusPriorityIds` (ordered status IDs), `excludedGameIds` (explicit exclusions) and
`releaseYear` (1900–2100; valid stored release dates only, mutually exclusive with
`gotyYear`/`playedYear`). `sortBy` also accepts `Metacritic` and `Steam`: games carrying
that rating source (`Metacritic`/empty/null or `SteamDB` respectively) are ranked first
by `Critic` descending (or ascending), followed by unranked games in name/ID order.
Base sorting is applied first, followed by stable `orderedGameIds` overrides;
when grouping is enabled, status priority is applied last. Limits are applied
after ordering. New matches preserve the configured base sort. Clear
`orderedGameIds` to restore base order, or `excludedGameIds` to restore exclusions.

`POST /api/playlists/{id}/items` accepts `{ gameId, statusId? }`. For automatic
lists, status is changed only when explicitly supplied; ownership, allowed
statuses and all remaining membership rules are validated before any write.
Game status and list exclusion changes commit together and use normal game
history recording. A limit can keep a matching game outside the visible list.

### Conditions, blocks and games added by hand

Every condition set in `rules` must hold; the values of one list are alternatives.
Besides the ones above, `rules` accepts `excludedStatusIds`, `playWithIds`,
`hasGrade`, `hasReview`, `hasReplays`, `hasAllArtwork`, `minStory`/`maxStory`,
`minCompletion`/`maxCompletion` and `minHours`/`maxHours` (hours), and inclusive
`yyyy-MM-dd` ranges `startedFrom`/`startedTo`, `finishedFrom`/`finishedTo` and
`addedFrom`/`addedTo`. Started and finished also look at replays.

`anyOf` is a list of further condition sets with the same fields: a game enters when
it meets the main ones **or** any whole set. `includedGameIds` holds games added by
hand, which belong to the list even without meeting its conditions.

`sortBy` also accepts `Story`, `Completion`, `Playtime`, `Score`, `Released`, `Added`,
`Updated`, `EffectiveGrade` and `EffectivePlayedDate`. Equal values go by name.

`POST /api/playlists/{id}/items` also accepts `alwaysInclude: true` on automatic
lists: it adds the game to `includedGameIds` and does not change the game.
`GET /api/playlists/{id}/fit/{gameId}` returns `{ matches, excluded, statusIds, unmet }`:
the active statuses that would make it fit and, for each set in order (the main one
first), the rule fields that the game does not meet.

### Pins, last opened and former views

`PUT /api/playlists/{id}/pin` accepts `{ pinned }` and `POST /api/playlists/{id}/opened`
records a visit. Summaries and details expose `pinned` and `lastOpenedAt`. Neither
call changes `updatedAt`.

Saved views no longer exist: `/api/gameviews` and the `viewId`/`viewName` filters were
removed. On start, and when an old copy is imported, each view becomes an automatic
playlist with the same games, once, and a Home row that showed it shows the playlist.
A view that no playlist can express is only kept in the database and in the copies.

### Shelves

`GET /api/playlists/shelves?preview=18` returns every playlist with its first games
in one request (`preview` from 1 to 40): `{ shelves: [{ playlist, gameIds }], games }`.
`playlist` is the usual summary and each game appears once in `games`, even when
several playlists show it.

### Several games at once

`POST /api/playlists/{id}/items/batch` accepts `{ gameIds }` (1 to 1000, no
repeats) and adds them at the end of a manual playlist in that order. Games that
are already in it stay where they are. It is all or nothing: 400 when they do not
fit in the maximum or the playlist is automatic, 404 for a game that is not yours.
`POST /api/playlists/{id}/items/remove` accepts the same body and takes the games
off the playlist; an automatic one excludes them. Both return the playlist.

`DELETE /api/playlists/{id}/items/{itemId}` excludes a game for automatic lists
(their synthetic `itemId` equals `gameId`); it never deletes or changes that game.
Automatic reorder requests contain game IDs; manual reorder requests contain
playlist-item IDs. Full-completion rules use manual completion or all recorded
Steam achievements unlocked, never the estimated `completion` duration.
