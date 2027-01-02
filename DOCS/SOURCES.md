# Wishlist sources

## Overview

Steam, gg.deals and AllKeyShop are built into the API and the web client. Any other
wishlist source is a server-side module that implements the shared contract in
`GamesDatabase.Sources`. The API loads modules from a folder chosen by the server
administrator; the web client asks the API which modules and link schemes it should
draw, so the public repositories never need to know a concrete external source.

Data flow:

1. `GET /api/steam/wishlist/sources` returns the loaded module metadata.
2. `GET /api/steam/wishlist/link-schemes` returns the link schemes the web may show.
3. During a wishlist analysis or single lookup the API runs the modules on the server and
   stores their observations in each game's `sources` dictionary, keyed by module id.
4. The web asks for `/sources` and `/link-schemes` once when the wishlist opens and renders
   one column, filter, sort option and detail card per module. With no modules the list is
   unchanged; an older API without these endpoints works as if the list were empty.

## Configuration

| Setting | Environment example | Purpose |
| --- | --- | --- |
| `Sources:Directory` | `Sources__Directory=/app/data/sources` | Folder with one subdirectory per module. No default |
| `Sources:TimeoutMilliseconds` | `Sources__TimeoutMilliseconds=8000` | Per-lookup deadline, 1-8000 ms |
| `Wishlist:Links:AllowedSchemes` | `Wishlist__Links__AllowedSchemes__0=steam` | Extra link schemes allowed besides `https` |

Each module directory needs `module.json` with an `assembly` property naming the
module DLL, for example `{"assembly":"OtherLibraries.dll"}`. The DLL and its `.deps.json`
must sit beside it. Modules are loaded into their own `AssemblyLoadContext` while sharing
the `GamesDatabase.Sources` assembly with the API. Their lookup work is executed inside the
server process: only install code you trust.

## Contract: `GamesDatabase.Sources` (net10.0, no dependencies)

```csharp
public interface IWishlistSource
{
    WishlistSourceInfo Info { get; }
    Task<WishlistSourceResult> FindAsync(WishlistSourceQuery query, CancellationToken token);
}
public sealed record WishlistSourceInfo(string Id, string Name, bool SkipsDlc,
    IReadOnlyList<WishlistSourceBadge> Badges);
public sealed record WishlistSourceBadge(string Id, string LabelEs, string LabelEn, string Tone);
public sealed record WishlistSourceQuery(int AppId, string Name, int? ReleaseYear, bool ExactTitle);
public sealed record WishlistSourceResult(string Status) // found | missing | review | unavailable
{
    public string? Url { get; init; }          // https only
    public string? BadgeId { get; init; }      // declared in Info.Badges
    public string? Size { get; init; }
    public string? Edition { get; init; }
    public string? CoverUrl { get; init; }     // https only
    public IReadOnlyList<string>? Tags { get; init; }
    public IReadOnlyList<WishlistSourceLink>? Links { get; init; }
    public bool AlreadyAvailable { get; init; }
    public DateTime? CheckedAt { get; init; }
}
public sealed record WishlistSourceLink(string Id, string LabelEs, string LabelEn, string Href);
```

Rules and trimming:

- `Id` matches `^[a-z][a-z0-9-]{1,30}$` and cannot be `steam`, `akp` or `ggdeals`. Duplicate ids
  reject the second module. `Name` is non-empty, up to 120 characters.
- `Badges`: up to 20, unique ids with the same pattern, non-empty labels up to 120 characters and
  `Tone` exactly `good`, `caution` or `bad`. Returned `BadgeId` must belong to the module.
- `Links`: up to 20, unique ids matching `^[a-z][a-z0-9-]{0,30}$`, trimmed labels of 1-80
  characters and an `Href` accepted by the link policy below.
- `found` is stored as `status: ok`; `missing` as `unknown` with `reason: noExactMatch`; `review`
  as `unknown` with `reason: needsReview`; `unavailable` as `unavailable` with
  `reason: unreachable`. Unknown or malformed results become `unavailable`.
- A lookup times out after `Sources:TimeoutMilliseconds` (8 s by default); after three
  consecutive failures a module rests for five minutes. A failing module never breaks startup or
  the rest of the analysis. `SkipsDlc: true` makes the API answer `skipped`/`dlc` without calling
  the module.
- A module missing from `Sources:Directory` does not delete its saved observations: they remain in
  the database, full backups and restores, and are hidden from normal responses. Unknown fields in
  observations and decisions are preserved.

## Link policy

Link safety is one rule in the API (`WishlistLinkPolicy`):

- `https` is always allowed (no credentials in the URL, non-empty host, up to 2048 characters).
- Every other scheme is disabled by default and enabled one by one through
  `Wishlist:Links:AllowedSchemes` (for example `steam` or `vscode`; via environment variables
  `Wishlist__Links__AllowedSchemes__0=steam`, `Wishlist__Links__AllowedSchemes__1=vscode`, or a
  comma-separated value).
- Always forbidden even if configured: `http`, `file`, `javascript`, `data`, `vbscript`, `blob`,
  `about`, `content`, `mailto`, `tel`, `ftp`, `ftps`, `ws`, `wss`, `view-source`, `jar`, `chrome`,
  `resource`, `ms-msdt`, `search-ms`, `shell`, `ldap`, `ldaps`, `smb`, `tftp`, `gopher`, `irc`.
- Disabled schemes are never shown: saved links, module links and lookup results are filtered
  before leaving the API. A module with a structurally valid but disabled scheme keeps working
  without those links; a forbidden or malformed link invalidates the module result.
- `GET /api/steam/wishlist/link-schemes` returns `https` followed by the enabled schemes. The web
  applies that list directly instead of keeping its own scheme list and warns next to a link when
  it opens another application.
- Imports only restore `https` links; other links may only come from a server-side module.
- Browser reports from the extension drop `Links` along with the other module-only fields; the
  extension can only claim and report `akp` tasks.

## API endpoints

- `GET /api/steam/wishlist/sources` (authenticated) → `[{ id, name, skipsDlc, badges }]`.
- `GET /api/steam/wishlist/link-schemes` (authenticated) → `["https", ...enabled]`.
- `GET /api/steam/wishlist/observations?country=ES` and analysis jobs return `sources` keyed by
  module id with the observation fields (`status`, `reason`, `sourceUrl`, `badgeId`, `size`,
  `edition`, `coverUrl`, `tags`, `links`, `alreadyAvailable`, `checkedAt`, `previous`, ...).

## Web behaviour

- One column per module (size linked to its page and localized badge with its `tone`), filter
  entry, order by state (`source:<id>`) and size (`size:<id>`), detail card with manual review,
  row menu entries for its page or `Links`, and per-module CSV/JSON export-import columns.
- Labels use `labelEs`/`labelEn` for the current language. With 0 modules there is no column,
  filter, order or gap; 1 module keeps the previous table; 2-3 modules scroll horizontally on
  desktop and use an adaptive card grid on phones. No module search is invented without a URL.
- A module with `status: ok` and `alreadyAvailable` counts as an alternative for the
  recommendation ("Already available on {name}"); `smallBuy` requires at least one module and all
  modules reporting `noExactMatch`/`manualMissing`. Without modules only prices decide.
- `https` links open in a new tab with `target="_blank" rel="noreferrer"`; other enabled schemes
  open without `target` and show the application notice.

## Example module: `examples/OtherLibraries`

"Other libraries" reads a local JSON file with games already owned elsewhere
(`[{ "name", "appId"?, "store", "url"?, "size"? }]`) and returns `found` with
`AlreadyAvailable = true`. It is a working guide and test fixture. Build it with:

```sh
dotnet build examples/OtherLibraries/OtherLibraries.csproj
```

Copy the output DLL, its `.deps.json`, `module.json` and a `games.json` such as
`[{"name":"Example","appId":123,"store":"Other store","url":"https://example.com/game","size":"12 GB"}]`
into a module subdirectory and point `Sources:Directory` to its parent.

## Writing a module

1. Reference `GamesDatabase.Sources`, implement `IWishlistSource` with a public parameterless
   constructor and keep the lookup quick and cancellable.
2. Publish `Info` with stable ids, both labels and valid tones; declare every `BadgeId` you return.
3. Return `https` URLs, bounded text/tags and at most 20 unique `Links`; do not return HTML.
4. Build a `module.json` and place the DLL, `.deps.json` and `module.json` in a subdirectory of
   `Sources:Directory`. Restart the API and check the logs for the loaded module id.
5. Test empty folders, bad modules, timeouts, invalid links and one complete flow (the repository
   tests cover these cases).
