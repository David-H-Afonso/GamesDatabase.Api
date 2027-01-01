# Wishlist sources

The server administrator can set `Sources:Directory` to a directory containing one
subdirectory per module. Each subdirectory needs a `module.json` with an
`assembly` property naming the module DLL. There is no default directory.
For example: `{"assembly":"OtherLibraries.dll"}`.

Reference `GamesDatabase.Sources`, implement `IWishlistSource`, and provide a
public parameterless constructor. `Info` describes the source and its badges;
`FindAsync` receives an AppID and title and must honour its cancellation token.
Results are data, not trusted HTML. URLs must use HTTPS. `Links` is an optional
list of up to 20 extra links `(Id, LabelEs, LabelEn, Href)` shown as downloads or
mirrors; labels are at most 80 characters.

Link safety follows one API rule. `https` is always allowed. Any other scheme is
disabled by default: the administrator enables schemes one by one with
`Wishlist:Links:AllowedSchemes` (for example `steam` or `vscode`; via environment
variables `Wishlist__Links__AllowedSchemes__0=steam`,
`Wishlist__Links__AllowedSchemes__1=vscode`). Disabled schemes are never shown:
saved links, module links and lookup results are filtered before leaving the API,
and a module keeps functioning without those links. Some schemes (`http`, `file`,
`javascript`, `data`, `vbscript`, `blob`, `mailto`, `ftp`, `ms-msdt`, `search-ms`,
`shell` and similar) are forbidden even if configured. Imports only accept
`https` links; other links may only come from a server-side module. Browser
reports from the extension drop `Links` along with the other module-only fields.
`GET /api/steam/wishlist/link-schemes` returns the allowed schemes so the web
shows the same rule without copying it.

The example in `examples/OtherLibraries` reads `games.json` alongside its DLL.
Build it with `dotnet build examples/OtherLibraries/OtherLibraries.csproj`, then
copy its DLL and `module.json` into a module subdirectory. A sample `games.json`:
`[{"name":"Example","appId":123,"store":"Other store","url":"https://example.com/game","size":"12 GB"}]`.

IDs use lowercase ASCII letters, digits and hyphens; they start with a letter
and contain 2-31 characters. `steam`, `akp` and `ggdeals` are reserved. Results
use `found`, `missing`, `review` or `unavailable`; badge IDs must be declared in
`Info`. Module lookups time out after eight seconds, with a five-minute pause
after three consecutive failures. `Sources:TimeoutMilliseconds` can shorten the
deadline for tests.

Only install code you trust: modules execute inside the server process.
