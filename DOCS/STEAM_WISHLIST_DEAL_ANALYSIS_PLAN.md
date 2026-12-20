# Steam wishlist and deal analysis — implementation plan

Status: combined wishlist analysis implemented locally, with release validation still pending for the owner's real Steam account, browser/VPN providers, and production backup/rollback. Updated 2026-12-18.

## Findings verified in source

- `User` already owns a SteamID/profile link; `SteamProfileService` handles that account relationship.
- `SteamController` is authenticated and exposes `/api/steam` routes for profile/library/import/sync/store metadata. No wishlist route/model was found in the API or frontend source search.
- `SteamAppCache` is keyed by AppID, stores `Price` as a formatted string plus general metadata, and `SteamStoreService` refreshes with a global TTL (`SteamSettings.AppCacheTtlDays`, default 7). It is not a suitable historic-price ledger: no numeric amount/currency/region/edition/timestamp history is modeled.
- `AdminSteamImport.tsx` already owns many Steam flows and has a related open UX split ticket. Wishlist should be a separate feature module/tab, not more logic in that large component.
- Existing `MetadataAutofillJobService` is a durable SQLite-backed explicit-work pattern (user ownership, idempotency, leases, retry/cancel, per-item checkpoints); `MetadataAutofillWorker` resumes persisted requested work. Steam bulk sync instead uses a process-local service/queue and is not durable.
- `GamesDbContext` has an EF migration workflow requirement; migrations must be generated with `dotnet ef`, never hand-written. Test host uses `Testing` environment and isolated databases.

## Source validation (2026-12-18)

- ITAD current API docs: https://docs.isthereanydeal.com/ . Docs state private personal use is permitted, API access is rate limited (default 1000 requests/5 minutes for verified-email accounts), 429 includes `Retry-After`, and clients must cache/respect limits. Terms prohibit an app that competes with ITAD or its projects and require using supplied data unchanged. This creates a blocker for using ITAD data in any public/competitive GDB distribution; do not wire it into a shared multi-user feature until owner/product use is cleared with ITAD. For private personal operation, keep API key server-side and owner-scoped/configured, never in browser bundles/logs.
- AllKeyShop browser-extension marketing page confirms it overlays prices on game pages across sites. The queried catalogue search URL returned a generic catalogue page in this environment, not verifiable product-offer data; no claim that server-side scraping works is justified.
- CasaOS read-only probes (2026-12-18): Steam Store root returns HTTP 200; AllKeyShop search returns HTTP 200 but redirects to `/blog/products/?search_name=...` (dynamic search shell; successful HTML fetch does not prove offer extraction); ArchivedCatalog TLS certificate validation fails with hostname/SAN mismatch. TLS validation was not bypassed. Therefore current CasaOS cannot safely scrape ArchivedCatalog; report unknown/unavailable and prefer browser-assisted evidence unless its endpoint/certificate is fixed and verifiable.
- The new API reader uses Steam's `/wishlist/profiles/{steamid64}/wishlistdata/?p=N`, disables redirects/cookies, caps reads at 40 pages/2,000 items, and only marks a read complete after a valid empty-object terminal page following at least one populated page. An empty first page is `unknown`, not proof of an empty list. Automated tests cover complete/partial/blocked/malformed/empty cases, but access to the owner's linked wishlist has not been live-tested. Private/session-only wishlists remain unsupported by this server route; do not infer empty from redirect, HTTP failure, or malformed content.

## Ordered work

1. Supplied DealForge v20 is saved as `DealForge/src/dealforge-v20.user.js` and passes `node --check`. It contains wishlist pagination; ArchivedCatalog reachability probe; hidden-tab AllKeyShop/ArchivedCatalog workers; score, Steam discount, Steam price, AKP price and original-order sorts; CSV/JSON export; and heuristic recommendations. The source is not byte-compared against a standalone attachment, and no sanitized provider-page fixtures exist yet.
2. **Implemented locally:** separate owner-scoped GDB wishlist records and import/reconciliation. Authenticated `GET /api/steam/wishlist`, `POST /api/steam/wishlist/import`, and `POST /api/steam/wishlist/import-from-steam`. The direct reader uses the linked public SteamID, does not send browser cookies, caps to 40 pages/2,000 items and treats blocked, malformed, failed, or truncated reads as incomplete. Incomplete reads never remove saved entries; confirmed complete snapshots do. It does not create owned GDB games. EF migration `AddSteamWishlistItems` generated; not applied to the live/local user database.
3. **Implemented locally:** immutable Steam price snapshots record provider, country, status, amount in minor units, currency, discount, free state, source URL, and checked time. This is separate from formatted `SteamAppCache.Price`. The authenticated owner-scoped read returns latest snapshots; unavailable price data is recorded as `unknown`, not a fabricated negative.
4. **Implemented locally:** persisted analysis jobs freeze active AppIDs, are owner-scoped and idempotent, allow one active job per user, cap the global active queue at eight, support progress/cancel/recovery via leases, and persist checkpoints per item. A DB-backed gate throttles Steam Store work across instances to one request/second. Transient errors use bounded retries with `Retry-After` or backoff (three attempts); terminal missing data is `unknown`. Jobs start only through an explicit user request; there is no scheduled refresh.
5. **Implemented locally:** one renewable-by-reclaim browser lease per job, job-scoped pairing, provider probes, skip/unknown and partial completion, validated result writes and prior valid observations per market. No new migration.
6. **Implemented locally:** Admin wishlist shows combined results with score/action, source timestamps, pagination, six sorts and CSV/JSON export. Recommendations use comparable prices and explicit variant evidence; no ITAD historical input.
7. **Implemented locally:** load unpacked DealForge on Chromium, pair an explicitly requested job and allow the API origin. Browser closure pauses external work; no recurring analysis is scheduled. Browser export is a manual fallback; if the full endpoint is not accessible, only rendered rows are exported and they cannot reconcile removals.
8. Tests, EF-generated migration, bilingual docs, backup/rollback rehearsal for any real DB migration, local UI verification, then owner-approved deployment/publication separately.

## Release gates / blockers

- ITAD permission for a shared/public comparison service.
- Live validation of the linked-account Steam wishlist reader and a browser-assisted fallback for private/session-only lists.
- Reliable/allowed AKP and ArchivedCatalog server-side access or a browser-assisted adapter; otherwise show unavailable/unknown without fabricated negatives.
- User-approved currency/region and whether periodic refresh is desired. Until explicitly configured, only user-triggered import/analyze/refresh is allowed.
- Production/local real DB migration not applied. Agree consistent SQLite backup and tested prior-binary rollback before any runtime/schema change on the existing database.

## Verification

- API full suite: 673 passed. Final wishlist and migration rerun: 15 passed, including SQLite integrity and foreign-key verification.
- Front `npm run test -- --run`: 2,462 passed in 208 files; build, lint and i18n passed.
- DealForge: five parser/matching tests and exact v20 source comparison passed. A Chromium fixture verified that the background worker opens an inactive tab, reports a blocked source after the popup closes and closes the worker tab.
- Live probes from the development connection: AllKeyShop redirected the legacy search to its catalogue page without a verified product result; the direct catalogue query timed out. ArchivedCatalog failed TLS hostname validation. No live offers or ArchivedCatalog matches were verified from this connection.
- `SteamWishlistTests`: focused wishlist tests pass, including fake-reader verification that partial Steam reads do not reconcile and only a complete terminal read can remove old rows. `SteamWishlistReaderTests` covers complete, partial, blocked, malformed and empty results.
- No migration was applied to the user's real database; EF integration tests used isolated databases. No commit, push or deployment was performed.
