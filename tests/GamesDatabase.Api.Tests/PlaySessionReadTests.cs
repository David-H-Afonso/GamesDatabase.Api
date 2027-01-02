using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using GamesDatabase.Api.Application.Interfaces;
using GamesDatabase.Api.Domain.Entities;
using GamesDatabase.Api.Infrastructure.Persistence;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace GamesDatabase.Api.Tests;

public sealed class PlaySessionReadTests
{
    [Fact]
    public async Task Monthly_and_game_reads_are_owned_and_use_local_start_day()
    {
        using var factory = new GamesDatabaseApiFactory();
        using var client = factory.CreateClient();
        int gameId, otherGameId;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<GamesDbContext>();
            var user = new User { Username = "fixture-a", Role = UserRole.Standard };
            var other = new User { Username = "fixture-b", Role = UserRole.Standard };
            db.Users.AddRange(user, other);
            await db.SaveChangesAsync();
            var status = new GameStatus { UserId = user.Id, Name = "Fixture" };
            var otherStatus = new GameStatus { UserId = other.Id, Name = "Other" };
            db.GameStatuses.AddRange(status, otherStatus);
            await db.SaveChangesAsync();
            var game = new Game { UserId = user.Id, StatusId = status.Id, Name = "Fixture game", Cover = "https://fixture.invalid/cover", Finished = "2026-03-01" };
            var otherGame = new Game { UserId = other.Id, StatusId = otherStatus.Id, Name = "Other game" };
            db.Games.AddRange(game, otherGame);
            await db.SaveChangesAsync();
            gameId = game.Id; otherGameId = otherGame.Id;
            CompanionSession Session(int owner, int? id, string start, string end) => new()
            {
                UserId = owner, GameId = id, SessionId = Guid.NewGuid(), Source = "steam", SourceGameId = Guid.NewGuid().ToString(),
                StartUnixSeconds = DateTimeOffset.Parse(start).ToUnixTimeSeconds(),
                EndUnixSeconds = DateTimeOffset.Parse(end).ToUnixTimeSeconds(), DurationSeconds = 7200
            };
            db.CompanionSessions.AddRange(
                Session(user.Id, game.Id, "2026-03-31T21:30:00Z", "2026-03-31T23:30:00Z"),
                Session(user.Id, game.Id, "2026-03-31T22:30:00Z", "2026-03-31T23:30:00Z"),
                Session(user.Id, game.Id, "2026-03-29T00:30:00Z", "2026-03-29T02:30:00Z"),
                Session(user.Id, null, "2026-03-20T00:00:00Z", "2026-03-20T02:00:00Z"),
                Session(other.Id, otherGame.Id, "2026-03-20T00:00:00Z", "2026-03-20T02:00:00Z"));
            await db.SaveChangesAsync();
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", scope.ServiceProvider.GetRequiredService<IAuthService>().GenerateToken(user));
        }
        using var response = await client.GetAsync("/api/collection/play-sessions?year=2026&month=3&timeZone=Europe%2FMadrid");
        response.EnsureSuccessStatusCode();
        Assert.True(response.Headers.CacheControl!.NoStore);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(14400, body.GetProperty("totalSeconds").GetInt64());
        Assert.Equal(2, body.GetProperty("playedDays").GetInt32());
        Assert.Equal(2, body.GetProperty("sessionCount").GetInt32());
        Assert.Equal("2026-03", body.GetProperty("firstMonth").GetString());
        Assert.Equal(31, body.GetProperty("days").GetArrayLength());
        Assert.Equal(7200, body.GetProperty("days")[30].GetProperty("seconds").GetInt64());
        var dayGame = Assert.Single(body.GetProperty("days")[30].GetProperty("games").EnumerateArray());
        Assert.Equal(gameId, dayGame.GetProperty("gameId").GetInt32());
        Assert.Equal(7200, dayGame.GetProperty("seconds").GetInt64());
        Assert.Empty(body.GetProperty("days")[19].GetProperty("games").EnumerateArray());
        Assert.Equal("https://fixture.invalid/cover", body.GetProperty("games")[0].GetProperty("game").GetProperty("cover").GetString());
        var statistics = await client.GetFromJsonAsync<JsonElement>("/api/collection/statistics?year=2026&month=3");
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(body.GetProperty("games")[0].GetProperty("game").GetRawText()),
            JsonNode.Parse(statistics.GetProperty("records")[0].GetProperty("game").GetRawText())));
        var april = await client.GetFromJsonAsync<JsonElement>("/api/collection/play-sessions?year=2026&month=4&timeZone=Europe%2FMadrid");
        Assert.Equal(0, april.GetProperty("totalSeconds").GetInt64());
        Assert.Equal(30, april.GetProperty("days").GetArrayLength());
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/games/{otherGameId}/play-sessions")).StatusCode);
        var gameResult = await client.GetFromJsonAsync<JsonElement>($"/api/games/{gameId}/play-sessions");
        Assert.Equal(14400, gameResult.GetProperty("totalSeconds").GetInt64());
        Assert.EndsWith("Z", gameResult.GetProperty("sessions")[0].GetProperty("startUtc").GetString());
        foreach (var query in new[] { "", "?year=1899&month=1&timeZone=UTC", "?year=2026&month=13&timeZone=UTC", "?year=2026&month=1&timeZone=invalid" })
            Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync("/api/collection/play-sessions" + query)).StatusCode);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "gda_fixture");
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync($"/api/games/{gameId}/play-sessions")).StatusCode);
        client.DefaultRequestHeaders.Authorization = null;
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/collection/play-sessions?year=2026&month=3&timeZone=UTC")).StatusCode);
    }

    [Fact]
    public async Task Empty_library_returns_zero_days_and_null_summaries()
    {
        using var factory = new GamesDatabaseApiFactory();
        using var client = factory.CreateClient();
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<GamesDbContext>();
            var user = new User { Username = "empty-fixture", Role = UserRole.Standard };
            db.Users.Add(user);
            await db.SaveChangesAsync();
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", scope.ServiceProvider.GetRequiredService<IAuthService>().GenerateToken(user));
        }
        var body = await client.GetFromJsonAsync<JsonElement>("/api/collection/play-sessions?year=2024&month=2&timeZone=UTC");
        Assert.Equal(0, body.GetProperty("totalSeconds").GetInt64());
        Assert.Equal(JsonValueKind.Null, body.GetProperty("firstMonth").ValueKind);
        Assert.Equal(JsonValueKind.Null, body.GetProperty("longest").ValueKind);
        Assert.Equal(29, body.GetProperty("days").GetArrayLength());
        Assert.Empty(body.GetProperty("games").EnumerateArray());
    }
}
