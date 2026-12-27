using System.Net;
using System.Text.Json;
using GamesDatabase.Api.Application.Interfaces;
using GamesDatabase.Api.Contracts.Steam;
using GamesDatabase.Api.Domain.Entities;
using GamesDatabase.Api.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace GamesDatabase.Api.Application.Services.Steam;

/// <summary>Reads the yearly Steam Replay that the user shares, without a key or a session.</summary>
public sealed class SteamReplayService(HttpClient httpClient, ISteamWishlistReader store, GamesDbContext db, TimeProvider clock) : ISteamReplayService
{
    public const int FirstYear = 2022;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async Task<List<SteamReplayDto>> ListAsync(int userId, CancellationToken cancellationToken = default)
    {
        var rows = await db.SteamReplays.AsNoTracking().Where(row => row.UserId == userId)
            .OrderByDescending(row => row.Year).ToListAsync(cancellationToken);
        if (rows.Count == 0) return [];
        var owned = (await db.Games.AsNoTracking().Where(game => game.UserId == userId && game.SteamAppId != null)
                .OrderBy(game => game.Id).Select(game => new { game.Id, game.Name, AppId = game.SteamAppId!.Value }).ToListAsync(cancellationToken))
            .GroupBy(game => game.AppId).ToDictionary(group => group.Key, group => group.First());
        // A game that was added by hand has no AppID. Its title keeps it from looking absent and being added twice.
        var titled = (await db.Games.AsNoTracking().Where(game => game.UserId == userId && game.SteamAppId == null)
                .OrderBy(game => game.Id).Select(game => new { game.Id, game.Name }).ToListAsync(cancellationToken))
            .GroupBy(game => SteamProfileService.NormalizeName(game.Name)).Where(group => group.Key.Length > 0)
            .ToDictionary(group => group.Key, group => group.First().Id);
        int? InLibrary(SteamReplayGame game) => owned.TryGetValue(game.AppId, out var match) ? match.Id
            : game is { IsDemo: false, Name: not null } && titled.TryGetValue(SteamProfileService.NormalizeName(game.Name), out var id) ? id : null;
        return rows.Select(row =>
        {
            var replay = JsonSerializer.Deserialize<SteamReplaySummary>(row.DataJson, Json) ?? new();
            // Steam has no name for some games that left the store.
            foreach (var game in replay.Games) game.Name ??= owned.GetValueOrDefault(game.AppId)?.Name;
            return new SteamReplayDto
            {
                Year = row.Year,
                FetchedAt = row.FetchedAt,
                Replay = replay,
                GameIds = replay.Games.Select(game => (game.AppId, Id: InLibrary(game))).Where(game => game.Id != null).ToDictionary(game => game.AppId, game => game.Id!.Value)
            };
        }).ToList();
    }

    public async Task<List<SteamReplayImportResult>?> ImportAsync(int userId, CancellationToken cancellationToken = default)
    {
        var steamId = await db.Users.Where(user => user.Id == userId).Select(user => user.SteamId).SingleOrDefaultAsync(cancellationToken);
        if (steamId is not { Length: 17 } || !steamId.All(char.IsAsciiDigit)) return null;

        var now = clock.GetUtcNow().UtcDateTime;
        var results = new List<SteamReplayImportResult>();
        var read = new Dictionary<int, SteamReplaySummary>();
        // Steam publishes each one in December.
        for (var year = now.Month == 12 ? now.Year : now.Year - 1; year >= FirstYear; year--)
        {
            var (status, replay) = await ReadAsync(steamId, year, cancellationToken);
            if (replay is not null) read[year] = replay;
            results.Add(new(year, status));
            if (status == "blocked") break;
        }
        if (read.Count == 0) return results;

        var saved = await db.SteamReplays.Where(row => row.UserId == userId).ToDictionaryAsync(row => row.Year, cancellationToken);
        var details = await store.ReadStoreItemsAsync(read.Values.SelectMany(replay => replay.Games).Select(game => game.AppId).Distinct().ToArray(), cancellationToken);
        // A name that Steam no longer gives was perhaps kept from an earlier read.
        var known = saved.Values.SelectMany(row => JsonSerializer.Deserialize<SteamReplaySummary>(row.DataJson, Json)?.Games ?? [])
            .Where(game => game.Name is not null).GroupBy(game => game.AppId).ToDictionary(group => group.Key, group => group.First());
        foreach (var (year, replay) in read)
        {
            foreach (var game in replay.Games)
            {
                var detail = details.GetValueOrDefault(game.AppId);
                var earlier = known.GetValueOrDefault(game.AppId);
                game.Name = detail.Name ?? earlier?.Name;
                game.HeaderImageUrl = detail.Header is { Length: > 0 } header ? header : earlier?.HeaderImageUrl;
            }
            if (!saved.TryGetValue(year, out var row)) db.SteamReplays.Add(row = new SteamReplay { UserId = userId, Year = year });
            row.DataJson = JsonSerializer.Serialize(replay, Json);
            row.FetchedAt = now;
        }
        await db.SaveChangesAsync(cancellationToken);
        return results;
    }

    /// <summary>The title that a saved Replay has for a game, if any.</summary>
    internal static string? GameName(string dataJson, int appId) =>
        JsonSerializer.Deserialize<SteamReplaySummary>(dataJson, Json)?.Games.FirstOrDefault(game => game.AppId == appId)?.Name;

    private async Task<(string Status, SteamReplaySummary? Replay)> ReadAsync(string steamId, int year, CancellationToken token)
    {
        try
        {
            using var response = await httpClient.GetAsync(
                $"https://api.steampowered.com/ISaleFeatureService/GetUserYearInReview/v1/?steamid={steamId}&year={year}", token);
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests) return ("blocked", null);
            if (!response.IsSuccessStatusCode) return ("failed", null);
            await using var stream = await response.Content.ReadAsStreamAsync(token);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: token);
            if (!document.RootElement.TryGetProperty("response", out var body) || body.ValueKind != JsonValueKind.Object) return ("failed", null);
            var stats = Child(Child(body, "stats"), "playtime_stats");
            var replay = Summarize(stats, Child(body, "distribution"));
            return replay.Seconds > 0 && replay.Games.Count > 0 ? ("saved", replay) : ("notShared", null);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception error) when (error is JsonException or InvalidOperationException or FormatException or HttpRequestException or IOException or OperationCanceledException)
        {
            return ("failed", null);
        }
    }

    private static SteamReplaySummary Summarize(JsonElement stats, JsonElement distribution)
    {
        var total = Child(stats, "total_stats");
        var summary = Child(stats, "summary_stats");
        var streak = Child(stats, "playtime_streak");
        var numbers = Child(stats, "by_numbers");
        var months = Rows(stats, "months").Select(month => new SteamReplayMonth
        {
            Month = Date(month, "rtime_month")?.Month ?? 0,
            Seconds = Long(Child(month, "stats"), "total_playtime_seconds"),
            Sessions = Number(Child(month, "stats"), "total_sessions"),
            Games = Rows(month, "appid").GroupBy(game => Number(game, "appid"))
                .ToDictionary(group => group.Key, group => group.Sum(game => Long(Child(game, "stats"), "total_playtime_seconds")))
        }).Where(month => month.Month > 0).OrderBy(month => month.Month).ToList();
        // Steam only adds up the ten most played games; the months have every one.
        var seconds = months.SelectMany(month => month.Games).GroupBy(game => game.Key).ToDictionary(group => group.Key, group => group.Sum(game => game.Value));
        var games = Rows(stats, "game_summary").Where(game => Number(game, "appid") > 0 && !Flag(game, "playtest"))
            .DistinctBy(game => Number(game, "appid"))
            .Select(game => new SteamReplayGame
            {
                AppId = Number(game, "appid"),
                Seconds = seconds.GetValueOrDefault(Number(game, "appid")),
                Sessions = Number(game, "total_sessions"),
                IsNew = Flag(game, "new_this_year"),
                IsDemo = Flag(game, "demo")
            }).OrderByDescending(game => game.Seconds).ThenBy(game => game.AppId).ToList();
        return new()
        {
            Seconds = Long(total, "total_playtime_seconds"),
            Sessions = Number(total, "total_sessions"),
            NewGames = games.Count(game => game.IsNew && !game.IsDemo),
            Demos = Number(stats, "demos_played"),
            Achievements = Number(summary, "total_achievements"),
            RareAchievements = Number(summary, "total_rare_achievements"),
            GamesWithAchievements = Number(summary, "total_games_with_achievements"),
            LongestStreakDays = Number(streak, "longest_consecutive_days"),
            StreakStart = Date(streak, "rtime_start"),
            Shares = new()
            {
                Deck = Number(total, "deck_playtime_percentagex100"),
                Controller = Number(total, "controller_playtime_percentagex100"),
                Linux = Number(total, "linux_playtime_percentagex100"),
                Windows = Number(total, "windows_playtime_percentagex100"),
                Mac = Number(total, "macos_playtime_percentagex100"),
                Vr = Number(total, "vr_playtime_percentagex100")
            },
            Average = Number(numbers, "games_played_avg") is > 0 and var average
                ? new(average, Number(numbers, "achievements_avg"), Number(numbers, "game_streak_avg")) : null,
            Releases = Number(distribution, "recent_cutoff_year") is > 0 and var recent
                ? new(Number(distribution, "new_releases"), Number(distribution, "recent_releases"), Number(distribution, "classic_releases"), recent) : null,
            Months = months,
            Games = games
        };
    }

    private static JsonElement Child(JsonElement parent, string name) =>
        parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(name, out var child) ? child : default;
    private static IEnumerable<JsonElement> Rows(JsonElement parent, string name) =>
        Child(parent, name) is { ValueKind: JsonValueKind.Array } rows ? rows.EnumerateArray() : [];
    private static long Long(JsonElement parent, string name) => Child(parent, name) switch
    {
        { ValueKind: JsonValueKind.Number } value when value.TryGetInt64(out var number) => number,
        { ValueKind: JsonValueKind.String } value when long.TryParse(value.GetString(), out var number) => number,
        _ => 0
    };
    private static int Number(JsonElement parent, string name) => (int)Math.Clamp(Long(parent, name), 0, int.MaxValue);
    private static bool Flag(JsonElement parent, string name) => Child(parent, name).ValueKind == JsonValueKind.True;
    private static DateOnly? Date(JsonElement parent, string name) => Long(parent, name) is > 0 and < 253402300800 and var seconds
        ? DateOnly.FromDateTime(DateTimeOffset.FromUnixTimeSeconds(seconds).UtcDateTime) : null;
}
