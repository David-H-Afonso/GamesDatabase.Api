using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using GamesDatabase.Api.Application.Interfaces;
using GamesDatabase.Api.Contracts;
using GamesDatabase.Api.Domain.Entities;
using GamesDatabase.Api.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace GamesDatabase.Api.Tests;

public sealed class BulkUpdateFieldsTests(GamesDatabaseApiFactory factory) : IClassFixture<GamesDatabaseApiFactory>
{
    private sealed record Library(HttpClient Client, int UserId, int[] GameIds, int PlayingId, int DoneId, int[] PeopleIds);

    private async Task<Library> Create()
    {
        var client = factory.CreateClient();
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<GamesDbContext>();
        var user = new User { Username = "Bulk-fields-" + Guid.NewGuid().ToString("N"), Role = UserRole.Standard };
        db.Users.Add(user);
        await db.SaveChangesAsync();
        var playing = new GameStatus { UserId = user.Id, Name = "Playing fixture" };
        var done = new GameStatus { UserId = user.Id, Name = "Done fixture" };
        var people = new[] { "Ada", "Bruno", "Carla" }.Select(name => new GamePlayWith { UserId = user.Id, Name = name }).ToArray();
        db.AddRange(playing, done);
        db.AddRange(people);
        await db.SaveChangesAsync();
        var games = new[] { "Amber Signal", "Willow Protocol" }
            .Select(name => new Game { UserId = user.Id, StatusId = playing.Id, Name = name, Grade = 70, Started = "2026-01-02" }).ToArray();
        db.Games.AddRange(games);
        await db.SaveChangesAsync();
        db.GamePlayWithMappings.Add(new GamePlayWithMapping { GameId = games[0].Id, PlayWithId = people[0].Id });
        await db.SaveChangesAsync();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", scope.ServiceProvider.GetRequiredService<IAuthService>().GenerateToken(user));
        return new(client, user.Id, [.. games.Select(game => game.Id)], playing.Id, done.Id, [.. people.Select(person => person.Id)]);
    }

    private static async Task<GameDto[]> Read(Library library) =>
        await Task.WhenAll(library.GameIds.Select(async id => (await library.Client.GetFromJsonAsync<GameDto>($"/api/games/{id}"))!));

    private async Task<List<GameHistoryEntry>> History(Library library)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<GamesDbContext>().GameHistoryEntries.AsNoTracking().Where(entry => entry.UserId == library.UserId).ToListAsync();
    }

    [Fact]
    public async Task Every_field_reaches_every_chosen_game_and_its_history()
    {
        var library = await Create();
        var response = await library.Client.PatchAsJsonAsync("/api/games/bulk", new
        {
            gameIds = library.GameIds, statusId = library.DoneId, favorite = true, grade = 85, started = "2026-02-03", finished = "2026-03-04",
            released = "2025-05-06", developer = "  Synthetic Studio ", manualCompletion = "full", isCheaperByKey = true
        });
        response.EnsureSuccessStatusCode();
        foreach (var game in await Read(library))
        {
            Assert.Equal((library.DoneId, true, 85, "2026-02-03", "2026-03-04", "2025-05-06", "Synthetic Studio", "full", true),
                (game.StatusId, game.Favorite, game.Grade, game.Started, game.Finished, game.Released, game.Developer, game.ManualCompletion, game.IsCheaperByKey));
            Assert.Equal("manual", game.SteamFinishedSource);
        }
        var history = await History(library);
        foreach (var id in library.GameIds)
        {
            var status = Assert.Single(history, entry => entry.GameId == id && entry.Field == "Status");
            Assert.Equal(("Playing fixture", "Done fixture"), (status.OldValue, status.NewValue));
            Assert.Contains(history, entry => entry.GameId == id && entry.Field == "Finished" && entry.NewValue == "2026-03-04");
        }

        // Saving the same again is not an edit.
        (await library.Client.PatchAsJsonAsync("/api/games/bulk", new { gameIds = library.GameIds, statusId = library.DoneId, grade = 85 })).EnsureSuccessStatusCode();
        Assert.Equal(history.Count, (await History(library)).Count);
    }

    [Fact]
    public async Task Clearing_is_explicit_and_a_null_changes_nothing()
    {
        var library = await Create();
        (await library.Client.PatchAsJsonAsync("/api/games/bulk", new { gameIds = library.GameIds, grade = (int?)null, favorite = true })).EnsureSuccessStatusCode();
        Assert.All(await Read(library), game => Assert.Equal(70, game.Grade));
        (await library.Client.PatchAsJsonAsync("/api/games/bulk", new { gameIds = library.GameIds, clear = new[] { "grade", "started", "playWithIds" } })).EnsureSuccessStatusCode();
        Assert.All(await Read(library), game => { Assert.Null(game.Grade); Assert.Null(game.Started); Assert.Empty(game.PlayWithIds); Assert.True(game.Favorite); });
    }

    [Theory]
    [InlineData("add", new[] { 0, 1 }, new[] { 1 })]
    [InlineData("remove", new[] { 0 }, new int[0])]
    [InlineData("replace", new[] { 1 }, new[] { 1 })]
    [InlineData(null, new[] { 1 }, new[] { 1 })]
    public async Task People_are_added_removed_or_replaced(string? mode, int[] first, int[] second)
    {
        var library = await Create();
        (await library.Client.PatchAsJsonAsync("/api/games/bulk", new { gameIds = library.GameIds, playWithIds = new[] { library.PeopleIds[1] }, playWithMode = mode })).EnsureSuccessStatusCode();
        var games = await Read(library);
        Assert.Equal(first.Select(index => library.PeopleIds[index]), games[0].PlayWithIds.Order());
        Assert.Equal(second.Select(index => library.PeopleIds[index]), games[1].PlayWithIds.Order());
    }

    [Fact]
    public async Task A_comment_is_appended_replaced_or_cleared_and_each_game_keeps_its_own_history()
    {
        var library = await Create();
        (await library.Client.PutAsJsonAsync($"/api/games/{library.GameIds[0]}", new { comment = "Mine" })).EnsureSuccessStatusCode();
        async Task Patch(object body) => (await library.Client.PatchAsJsonAsync("/api/games/bulk", body)).EnsureSuccessStatusCode();

        // The second save is the retry of an answer that was lost.
        foreach (var _ in new[] { 1, 2 }) await Patch(new { gameIds = library.GameIds, comment = " Added ", commentMode = "append" });
        Assert.Equal(["Mine\nAdded", "Added"], (await Read(library)).Select(game => game.Comment));
        var history = (await History(library)).Where(entry => entry.Field == "Comment").ToList();
        Assert.Equal(3, history.Count);
        Assert.Contains(history, entry => entry.GameId == library.GameIds[0] && entry.OldValue == "Mine" && entry.NewValue == "Mine\nAdded");
        Assert.Contains(history, entry => entry.GameId == library.GameIds[1] && entry.OldValue == null && entry.NewValue == "Added");

        await Patch(new { gameIds = library.GameIds, comment = "Same" });
        Assert.All(await Read(library), game => Assert.Equal("Same", game.Comment));
        await Patch(new { gameIds = library.GameIds, clear = new[] { "comment" } });
        Assert.All(await Read(library), game => Assert.Null(game.Comment));
    }

    [Theory]
    [InlineData("""{"grade":101}""")]
    [InlineData("""{"finished":"04/03/2026"}""")]
    [InlineData("""{"developer":"   "}""")]
    [InlineData("""{"manualCompletion":"half"}""")]
    [InlineData("""{"playWithMode":"merge"}""")]
    [InlineData("""{"comment":"  "}""")]
    [InlineData("""{"comment":"Note","commentMode":"merge"}""")]
    [InlineData("""{"comment":"Note","clear":["comment"]}""")]
    [InlineData("""{"clear":["statusId"]}""")]
    [InlineData("""{"grade":50,"clear":["grade"]}""")]
    public async Task A_rejected_value_changes_no_game(string fields)
    {
        var library = await Create();
        var body = System.Text.Json.Nodes.JsonNode.Parse(fields)!.AsObject();
        body["gameIds"] = new System.Text.Json.Nodes.JsonArray([.. library.GameIds.Select(id => (System.Text.Json.Nodes.JsonNode)id)]);
        body["favorite"] = true;
        Assert.Equal(HttpStatusCode.BadRequest, (await library.Client.PatchAsJsonAsync("/api/games/bulk", body)).StatusCode);
        Assert.All(await Read(library), game => { Assert.False(game.Favorite); Assert.Equal(70, game.Grade); });
        Assert.Empty(await History(library));
    }
}
