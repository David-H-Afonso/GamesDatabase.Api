# Play sessions

These read-only endpoints require the normal web login, not a Companion token. Responses are `Cache-Control: no-store`; timestamps are UTC ISO 8601 and durations are integer seconds. They do not change manual or Steam playtime.

## `GET /api/games/{gameId}/play-sessions`

Returns `{ totalSeconds, sessions }`, newest first. Each session has `startUtc`, nullable `endUtc`, `seconds` and `records`; each record has `source`, `startUtc`, nullable `endUtc` and `seconds`. An unowned game returns 404; an owned game without records returns an empty list.

## `GET /api/collection/play-sessions?year=2026&month=3&timeZone=Europe%2FMadrid`

All parameters are required. The year must be 1900–2100, the month 1–12, and the time zone an available IANA identifier; invalid input returns 400.

Returns `totalSeconds`, `playedDays`, `sessionCount`, nullable `longest` (`gameId`, `gameName`, `startUtc`, `seconds`), nullable `firstMonth` (`yyyy-MM`), `days` (`day`, `seconds`, `games` with `gameId` and `seconds`, most played first; zero days included) and `games` (`game`, `seconds`, `sessions`) ordered by seconds descending, then name. The game has the collection statistics shape. Sessions are merged before filtering and assigned in full to their start's local calendar day. Only linked games belonging to the account count.

Records with an end and duration at most 16 hours merge on strict overlap, counting covered time once; a single reliable record retains its supplied duration. Other records attach to the reliable group with the greatest overlap, or remain separate. An open record can attach from two minutes before a group starts until before it ends; alone, it contributes zero seconds.
