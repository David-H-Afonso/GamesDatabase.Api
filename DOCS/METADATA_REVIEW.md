# Attributed metadata review v2

[Español](METADATA_REVIEW.es.md) · [Guided contracts](GUIDED_LIBRARY.md)

Single-game review v2 itself needs no schema change. Persistent jobs described
below add `AddMetadataAutofillJobs`; adopt the compatible API and back up SQLite
before startup. These additions belong to current source, not every older release.

## Preview and apply

Both routes require the normal authenticated owner context and return `no-store`:

```http
POST /api/games/{gameId}/metadata/preview
Content-Type: application/json

{
  "overwrite": false,
  "includeArtwork": true,
  "includeDurations": true,
  "includeCritic": true,
  "reviewVersion": 2
}
```

Optional identities are `steamAppId`, `wikidataId`, `dekuDealsSlug` and `launchBoxId`; validate and
retain deliberate choices across subsequent edition selection. A stored Steam App
ID cannot be changed through this endpoint. `reviewVersion` defaults to 1; group
flags default true. Preview is bounded to 60 requests/minute per account.
Optional `bestMatch: true` also accepts one unique cosmetic Steam/Wikidata title
match; exact matches stay preferred. Deku accepts unique cosmetic matches too.
Numbers and edition words remain significant; no first/fuzziest result is guessed.
Matches include nullable `releaseYear` and a `platforms` list. Known year/platform
conflicts cannot be merged. Explicit Wikidata IDs are resolved directly rather
than depending on search ranking; full published aliases are valid identity evidence.
Changing a root edition clears stale secondary choices in the web client.

The result includes `overwrite`, `reviewVersion`, `matches`, `notices`, `fields`
and an optional opaque `token`. Supported fields are `name`, `released`,
`developer`, `critic`, `logo`, `hero`, `cover`, `story`, `completion`.
Each proposal contains its reviewed `current`, `value`, `source` and public `url`.
Duration proposals retain exact `sourceHours` alongside positive integer-hour
`value` (nearest hour, halves upward, minimum one). Existing zero values are not
silently treated as empty.

Critic proposals add `criticProvider`, nullable `currentCriticProvider`, optional
`criticUrl`, and `criticScope`: `steam-edition`, `own-platform` or `listed-platform`. A PC
copy takes Steam's Metacritic first. Without it, and for every console copy, the score of
that same platform is read from the game's English Wikipedia article (`source: "wikipedia"`),
reached through its App ID or Wikidata entity. Deku's attributed Metacritic comes last: it does
not state a platform, so its OpenCritic is used when both differ by more than five points. A /10 user badge is not a critic rating. Provider/link pairs are validated.
The game stores the score plus actual provider; public links/scope are review evidence,
not a new persisted HTML/source document.

With `overwrite: true`, checked groups are searched even when populated; review v2
bypasses Deku's parsed search/item cache, never its cooldowns or blocks.
Equal values can be returned with `unchanged: true`, including provider comparison.
Missing data never authorizes clearing a field.

```http
POST /api/games/{gameId}/metadata/apply
Content-Type: application/json

{ "token": "<opaque reviewed plan>", "fields": ["developer", "critic"] }
```

The signed/encrypted ten-minute plan binds owner, game, fields, provider evidence,
overwrite mode and the reviewed edit timestamp. Apply validates all selected
fields, ownership and timestamp inside a transaction, then writes a sparse patch.
It returns `{ game, appliedFields, unchangedFields }`. `appliedFields` acknowledges
the exact selection; `unchangedFields` is its verified no-op subset. A complete
no-op does not change `UpdatedAt`, history or export-dirty flags.

Invalid/expired/tampered reviews return 400, another account's plan 403, missing/
foreign game 404, and a changed game 409. Clients must validate matching game ID,
field receipts, saved values and critic provider before reporting success. An
uncertain transport result is not permission to blindly repeat a mutation.

### Unified review

`unified: true` (v2 only) is what the web client sends. It resolves the game before its
images whatever the artwork source, and reuses recent source reads unless `refresh: true`.
`overwrite: true` returns filled fields too; the client decides what starts checked.

- `searchName` (1-250 characters) looks up another title. It never renames the game.
- `candidates` (up to 8) groups `matches` into games: `name`, `releaseYear`, `platforms`,
  `imageUrl`, `selected` and `sources`. Soundtracks, demos, DLC and unrelated titles are
  left out unless searched by name. Choosing one sends all its source IDs in one request.
- `confirmDekuDeals: true` with `dekuDealsSlug` accepts that page as the same game when the
  years or platforms differ. Without it the page is ignored and `editionMismatch` returned.
- Steam images come first, then SteamGridDB, official catalogs and LaunchBox. Both Steam
  heroes go first; an event poster goes last, like the 32-pixel community icon. SteamGridDB options go
  by votes, then official, then sharp enough; stylised, foreign-language and small ones go last. The
  first image is also the one "Replace" uses.
- To show the facts sooner, the web client first sends `includeArtwork: false` and then the
  same search with `includeArtwork: true`. The second reuses what was just read, and its
  signed plan covers facts and images. Independent sources are read at the same time.
- Two or three Deku pages with one title are settled when only one links the verified Steam
  App ID or names the same developer. Otherwise the client is still asked.

All lookups benefit from these rules: PC stores are the same platform as Steam; Deku pages
with one title are settled by the verified release year; a console game that reached Steam
later matches when the page lists PC and no other page has its title; and the Steam App ID
published by Wikidata links games whose store title differs. A store search without results
is repeated without its edition wording only to offer candidates.

## Compatibility, sources and automatic batches

- v1 retains the old Steam-Metacritic critic contract; the new server accepts v1
  plans. v2 uses a distinct DataProtection purpose. An old binary cannot decrypt a
  v2 OpenCritic plan and accidentally store it as Metacritic during rollback.
- Ordinary facts remain Steam-first/Wikidata-second. The bounded public Deku HTML
  provider returns critic data independently of whether HLTB estimates exist.
  It validates title/canonical URL/attribution, uses no cookies/redirects/keys,
  enforces 1MB/10s bounds and 403/429 cooldowns, and never contacts HLTB directly.
  Search sends the site's public plural `platforms` preference explicitly:
  `switch_2,switch,ps5,ps4,xbox_series,xbox_one,steam`. Omitting it limits anonymous
  discovery to Nintendo; singular `platform=all` does not expand search. The
  scope-specific cache revision does not reuse older filtered misses or parsed
  items, and does not change `reviewVersion` or bypass the shared cooldown.
  Missing Completionist remains missing rather than reusing Main + Extra.
- SteamDB automation is omitted under its [FAQ](https://steamdb.info/faq/); no bypass.
  Without a Metacritic or OpenCritic score, `steamreviews` proposes the rating calculated
  from Steam's review figures (ten or more) with SteamDB's published formula, never over a
  saved Metacritic/OpenCritic score. `GET /api/steam/app/{appId}/steamdb-rating` returns
  the same calculation on demand and saves nothing.
  New Steam store/library import and missing-critic sync retain only valid actual
  Steam Metacritic scores. Existing curated/legacy ratings are not rewritten.
- The durable batch below freezes up to 1,000 owned targets and uses these same
  signed preview/Apply operations sequentially. A unique active-user slot prevents
  concurrent batches for one account; source reads respect provider cooldowns.
  Missing optional data and identical ratings are not ambiguous identities.
- Post-import opt-in targets only confirmed created/linked receipts after their
  selected settings succeed. Failure/retry is metadata-only, never another import.
  Personal progress, notes, grades, play dates and Steam linkage are outside the
  enrichment plan. Artwork refresh uses one verified role, not clear-then-player-sync.

## Persistent, explicitly requested jobs

### Non-Steam artwork and provider failures

The lookup compares original logos and covers from the confirmed edition through
optional SteamGridDB, public LaunchBox pages, official Nintendo resources and
verified Wikidata/Wikimedia or Deku-linked artwork. Logo selection prefers actual
transparency and visible pixels. A third-party cover replaces a published Steam
candidate only when it has more pixels and matches the Steam art. Hero keeps its
Steam-first selection and uses these sources when missing. Artwork sources never
supply critic/catalog fields. `STEAMGRIDDB_API_KEY` / `ArtworkSources:SteamGridDbApiKey` is an optional
backend secret, sent only to the documented SteamGridDB API, not CDNs or clients.
Without it, the other sources remain available.

Discovery is bounded and cached; URLs use an HTTPS host/path allowlist, requests
have no cookies/automatic redirects, and 403/429 Retry-After windows are respected.
Raster bytes must fully decode within 8MB/20MP and fit the requested role. Public
LaunchBox HTML is kept compressed for 30 minutes and image verification for 24 hours; explicit
replacement refreshes these caches without bypassing cooldowns. Deku empty searches
expire after five minutes, not an hour. Its page also supplies verified release dates
and artwork when critic/duration fields need no changes.

`chooseArtworkIdentity` asks for a platform-specific LaunchBox choice;
`editionMismatch` reports conflicting editions without merging them. Source errors
use `wikidataUnavailable`, `catalogSourceUnavailable` or `artworkSourceUnavailable`
and preserve Retry-After, rather than reporting an authoritative empty search.

```http
POST /api/metadata-autofill/jobs
Content-Type: application/json

{
  "clientRequestId": "a49f71b2-6db0-4b9d-8a91-79956e92cbcd",
  "gameIds": [101, 102],
  "overwrite": true,
  "acceptListedPlatformCritic": true
}
```

Start returns 202 with the owned job. IDs must be positive, distinct and all owned;
invalid/mixed scope is rejected as a whole. Same owner/key/payload returns the
same job; changing that payload or starting another active scope returns 409.
At most 16 active jobs are queued globally. The boolean platform choice is explicit:
Replace's UI confirmation discloses it once, while empty-only defaults false.
It accepts a reliable matching edition's attributed rating, not a verified Steam
platform match. Steam-edition Metacritic still wins; actual providers are retained.

| Route | Purpose |
| --- | --- |
| `GET /api/metadata-autofill/jobs/current?includeItems=false` | Active/latest non-dismissed owned summary; JSON `null` if absent |
| `GET /api/metadata-autofill/jobs?skip=0&take=10` | Owned history summaries, including dismissed earlier results |
| `GET /api/metadata-autofill/jobs/{id}` | Retained per-item fields/notices/statuses |
| `POST /api/metadata-autofill/jobs/{id}/cancel` | Stop pending work without undoing committed changes |
| `POST /api/metadata-autofill/jobs/{id}/retry` | Explicitly retry failed/partial/cancelled metadata only |
| `POST /api/metadata-autofill/jobs/{id}/dismiss` | Hide an inactive banner, not delete history |
| `POST /api/metadata-autofill/jobs/{id}/accept-listed-critics` | One explicit acceptance for platform-only rating choices; genuine ambiguity remains |
| `POST /api/metadata-autofill/jobs/{id}/items/{gameId}/review` | Apply an explicit fresh `{token,fields}` review and resolve only that item atomically |
| `POST /api/metadata-autofill/jobs/{id}/items/{gameId}/keep` | Close that pending item without changing the game |

Every route requires the authenticated owner and `no-store`; foreign job IDs return
404. DTOs contain safe status codes, public matches and actual saved field names,
never auth credentials or plan tokens. Counts distinguish processed, updated,
unchanged, choices, partial, failed and cancelled; `completed` does not mean every
optional source supplied data. A review can coexist with fields already saved.

The worker starts no unsolicited scan. It consumes only persisted explicit work,
claims a two-minute process lease and checkpoints every item. The game mutation,
history and durable job receipt share one SQLite transaction. If a commit response
is uncertain, the ledger—not a repeated blind write—determines recovery. Games are saved
one at a time and in order, while the sources of the next three are read ahead. After 40
lookups in a row it slows to one every 1.75 s to respect Steam's limits. Closing
the browser/logging out stops only observation; API restart resumes pending work
after the previous lease expires. The server must be running to process work.

Provider Retry-After/cooldown pauses are persisted per job. Transient source notices
receive at most three read attempts per item; successful/unchanged fields are not
reapplied on explicit retry. A concurrent game edit is left for fresh review.
Manual review of one completed item preserves siblings and another item's live
lookup lease. Earlier batches remain recoverable when a new one starts. SQLite
backup includes this operational state; CSV/ZIP library transfers do not resume it.

Persist deployed DataProtection keys privately. Prefer a compatible binary rollback
with additive data retained; old plans may require a new lookup. These contracts do
not authorize a migration, remote deployment or restoring over newer writes.
