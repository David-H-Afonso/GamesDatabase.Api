using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using GamesDatabase.Api.Application.Interfaces;
using GamesDatabase.Api.Application.Services.Steam;
using GamesDatabase.Api.Contracts.Steam;
using GamesDatabase.Api.Domain.Entities;
using GamesDatabase.Api.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace GamesDatabase.Api.Tests;

public sealed class SteamReplayTests(GamesDatabaseApiFactory factory) : IClassFixture<GamesDatabaseApiFactory>
{
    private const string Shared = """
        {"response":{"stats":{"account_id":1,"year":2026,"playtime_stats":{
          "total_stats":{"total_playtime_seconds":10800,"total_sessions":5,"deck_playtime_percentagex100":2500,"windows_playtime_percentagex100":7500},
          "games":[{"appid":620,"stats":{"total_playtime_seconds":9000}}],
          "playtime_streak":{"longest_consecutive_days":29,"rtime_start":1777334400},
          "months":[
            {"rtime_month":1769904000,"stats":{"total_playtime_seconds":7200,"total_sessions":2},"appid":[{"appid":620,"stats":{"total_playtime_seconds":5400}},{"appid":400,"stats":{"total_playtime_seconds":1800}}]},
            {"rtime_month":1767225600,"stats":{"total_playtime_seconds":3600,"total_sessions":3},"appid":[{"appid":620,"stats":{"total_playtime_seconds":3600}}]}],
          "game_summary":[{"appid":400,"new_this_year":true,"total_sessions":1},{"appid":620,"total_sessions":4},{"appid":7,"demo":true,"new_this_year":true,"total_sessions":1},{"appid":8,"playtest":true}],
          "demos_played":1,"summary_stats":{"total_achievements":12,"total_rare_achievements":2,"total_games_with_achievements":1},
          "by_numbers":{"games_played_avg":4,"achievements_avg":10,"game_streak_avg":6}}},
          "distribution":{"new_releases":10,"recent_releases":42,"classic_releases":48,"recent_cutoff_year":7}}}
        """;

    [Fact]
    public async Task Keeps_every_shared_year_with_its_real_hours_and_never_loses_one_that_Steam_stops_giving()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:"); await connection.OpenAsync();
        await using var db = new GamesDbContext(new DbContextOptionsBuilder<GamesDbContext>().UseSqlite(connection).Options);
        await DatabaseInitialization.InitializeAsync(db);
        var user = new User { Username = "Replay fixture", SteamId = "76561198000000001" };
        db.Users.Add(user); await db.SaveChangesAsync();
        var status = new GameStatus { UserId = user.Id, Name = "Played" }; db.GameStatuses.Add(status); await db.SaveChangesAsync();
        var game = new Game { UserId = user.Id, StatusId = status.Id, Name = "Portal 2", SteamAppId = 620 }; db.Games.Add(game); await db.SaveChangesAsync();
        var answers = new Dictionary<string, (HttpStatusCode Code, string Body)> { ["2026"] = (HttpStatusCode.OK, Shared), ["2024"] = (HttpStatusCode.OK, "<html>") };
        var asked = new List<string>();
        using var client = new HttpClient(new Handler(request =>
        {
            Assert.Equal("api.steampowered.com", request.RequestUri!.Host);
            var year = request.RequestUri.Query[^4..];
            asked.Add(year);
            var (code, body) = answers.GetValueOrDefault(year, (HttpStatusCode.OK, """{"response":{}}"""));
            return new HttpResponseMessage(code) { Content = new StringContent(body) };
        }));
        var store = new Store(new() { [620] = ("Portal 2", "https://shared.akamai.steamstatic.com/620.jpg") });
        var service = new SteamReplayService(client, store, db, new Clock(new(2026, 12, 27, 0, 0, 0, TimeSpan.Zero)));

        var results = await service.ImportAsync(user.Id);

        Assert.Equal([new(2026, "saved"), new(2025, "notShared"), new(2024, "failed"), new(2023, "notShared"), new(2022, "notShared")], results!);
        var kept = Assert.Single(await service.ListAsync(user.Id));
        Assert.Equal((2026, 10800L, 1, 29, new DateOnly(2026, 4, 28)), (kept.Year, kept.Replay.Seconds, kept.Replay.NewGames, kept.Replay.LongestStreakDays, kept.Replay.StreakStart!.Value));
        Assert.Equal([(620, 9000L, "Portal 2"), (400, 1800L, null), (7, 0L, null)], kept.Replay.Games.Select(row => (row.AppId, row.Seconds, row.Name)));
        Assert.Equal([1, 2], kept.Replay.Months.Select(month => month.Month));
        Assert.Equal(game.Id, Assert.Single(kept.GameIds).Value);

        game.SteamAppId = 400; await db.SaveChangesAsync();
        Assert.Equal("Portal 2", Assert.Single(await service.ListAsync(user.Id)).Replay.Games.Single(row => row.AppId == 400).Name);
        // Added by hand, without an AppID: it is not absent.
        game.SteamAppId = null; game.Name = "PORTAL\u2122  2"; await db.SaveChangesAsync();
        Assert.Equal(new() { [620] = game.Id }, Assert.Single(await service.ListAsync(user.Id)).GameIds);
        game.SteamAppId = 620; game.Name = "Portal 2"; await db.SaveChangesAsync();

        // Not shared any more, and a name that Steam no longer gives.
        answers.Clear(); store.Items.Clear();
        Assert.DoesNotContain(await service.ImportAsync(user.Id) ?? [], result => result.Status == "saved");
        Assert.Single(await service.ListAsync(user.Id));
        answers["2026"] = (HttpStatusCode.OK, Shared);
        await service.ImportAsync(user.Id);
        Assert.Equal("Portal 2", Assert.Single(await service.ListAsync(user.Id)).Replay.Games[0].Name);

        // Steam asked to stop: no more requests. And before December the year is not published.
        asked.Clear(); answers["2026"] = (HttpStatusCode.TooManyRequests, "");
        Assert.Equal([new(2026, "blocked")], (await service.ImportAsync(user.Id))!);
        Assert.Single(asked); asked.Clear();
        await new SteamReplayService(client, store, db, new Clock(new(2026, 11, 30, 0, 0, 0, TimeSpan.Zero))).ImportAsync(user.Id);
        Assert.Equal(["2025", "2024", "2023", "2022"], asked);
    }

    [Fact]
    public async Task Each_user_sees_only_their_own_and_importing_needs_a_linked_profile()
    {
        using var anonymous = factory.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/steam/replays")).StatusCode);
        using var first = await ClientAsync("HouseholdUserA");
        using var second = await ClientAsync("HouseholdUserB");
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<GamesDbContext>();
            var owner = await db.Users.SingleAsync(user => user.Username == "HouseholdUserA");
            db.SteamReplays.Add(new SteamReplay { UserId = owner.Id, Year = 2025, DataJson = """{"seconds":60}""" });
            await db.SaveChangesAsync();
        }
        Assert.Equal(60, Assert.Single((await first.GetFromJsonAsync<List<SteamReplayDto>>("/api/steam/replays"))!).Replay.Seconds);
        Assert.Empty((await second.GetFromJsonAsync<List<SteamReplayDto>>("/api/steam/replays"))!);
        var refused = await second.PostAsync("/api/steam/replays/import", null);
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Equal("steamNotLinked", (await refused.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
    }

    private async Task<HttpClient> ClientAsync(string username)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await factory.CreateWebTokenAsync(username));
        return client;
    }

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromResult(answer(request));
    }

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class Store(Dictionary<int, (string? Name, string Header)> items) : ISteamWishlistReader
    {
        public Dictionary<int, (string? Name, string Header)> Items { get; } = items;
        public Task<Dictionary<int, (string? Name, string Header)>> ReadStoreItemsAsync(IReadOnlyCollection<int> appIds, CancellationToken cancellationToken = default) =>
            Task.FromResult(Items.Where(item => appIds.Contains(item.Key)).ToDictionary());
        public Task<SteamWishlistReadResult> ReadAsync(string steamId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
