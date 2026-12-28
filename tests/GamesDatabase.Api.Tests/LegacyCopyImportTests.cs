using System.Net;
using System.Text;
using GamesDatabase.Api.Domain.Entities;
using GamesDatabase.Api.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;
using static GamesDatabase.Api.Tests.FullBackupFixture;

namespace GamesDatabase.Api.Tests;

/// <summary>Files made before copies were sealed, such as the ones production writes today.</summary>
public sealed class LegacyCopyImportTests : IDisposable
{
    private const string Owner = "LegacyOwner";
    private const string Head = "Type,Name,Color,IsActive,SortOrder,IsDefault,StatusType,Status,Started,Finished,Grade,Comment,IsPublic,GameId\n";
    private const string Catalog = "Status,Doing,#123456,False,1,False,None,,,,,,,\nReplayType,Again,#654321,True,0,False,None,,,,,,,\n";
    private readonly GamesDatabaseApiFactory factory = new();

    public void Dispose() => factory.Dispose();

    [Fact]
    public async Task Replays_without_a_start_date_are_not_duplicated_by_a_second_import()
    {
        var client = await ClientAsync(factory, Owner);
        var file = Head + Catalog + "Game,Old,,,,,,Doing,,,,,,\n"
            + "Replay,Old,,,,,,Again,,2024-01-01,70,first,,\nReplay,Old,,,,,,Again,,2025-01-01,80,second,,\nReplay,Old,,,,,,Again,,,,,,\n";

        for (var run = 0; run < 2; run++) Assert.Equal(HttpStatusCode.OK, (await ImportAsync(client, file)).StatusCode);

        Assert.Equal(3, await CountAsync((db, id) => db.GameReplays.CountAsync(replay => replay.UserId == id)));
    }

    [Fact]
    public async Task Catalog_names_with_accented_capitals_find_their_row()
    {
        var client = await ClientAsync(factory, Owner);
        await WithUserAsync(factory, Owner, async (db, userId) =>
        {
            db.AddRange(new GamePlatform { UserId = userId, Name = "Época" }, new GameStatus { UserId = userId, Name = "Último" });
            return await db.SaveChangesAsync();
        });
        var file = Head.Replace("GameId", "Platform") + "Platform,ÉPOCA,#123456,True,3,,,,,,,,,\nGame,Old,,,,,,ÚLTIMO,,,,,,ÉPOCA\n";

        Assert.Equal(HttpStatusCode.OK, (await ImportAsync(client, file)).StatusCode);

        var game = await WithUserAsync(factory, Owner, (db, userId) => db.Games.AsNoTracking().Where(row => row.UserId == userId)
            .Select(row => new { Status = row.Status.Name, Platform = row.Platform!.Name, row.Platform.SortOrder }).SingleAsync());
        Assert.Equal(new { Status = "Último", Platform = "Época", SortOrder = 3 }, game);
        Assert.Equal(1, await CountAsync((db, id) => db.GamePlatforms.CountAsync(row => row.UserId == id && row.SortOrder == 3)));
    }

    [Theory]
    [InlineData("Twin")]
    [InlineData("Ébano")]
    public async Task Replays_of_games_with_the_same_title_stay_on_their_own_game(string title)
    {
        var client = await ClientAsync(factory, Owner);
        var ids = await WithUserAsync(factory, Owner, async (db, userId) =>
        {
            var status = new GameStatus { UserId = userId, Name = "Doing" };
            var type = new GameReplayType { UserId = userId, Name = "Again" };
            var games = new[] { new Game { UserId = userId, Name = title, Status = status }, new Game { UserId = userId, Name = title, Status = status } };
            db.AddRange(type);
            db.Games.AddRange(games);
            await db.SaveChangesAsync();
            db.GameReplays.AddRange(games.Select((game, index) => new GameReplay { UserId = userId, GameId = game.Id, ReplayTypeId = type.Id, Started = "2024-01-01", Notes = $"twin {index}" }));
            await db.SaveChangesAsync();
            return games.Select(game => game.Id).ToArray();
        });
        // Old copies name the game of a replay only by its title, in any order.
        var file = Head + Catalog + $"Game,{title},,,,,,Doing,,,,,,\nGame,{title},,,,,,Doing,,,,,,\n"
            + $"Replay,{title},,,,,,Again,2024-01-01,,,twin 1,,\nReplay,{title},,,,,,Again,2024-01-01,,,twin 0,,\n";

        Assert.Equal(HttpStatusCode.OK, (await ImportAsync(client, file)).StatusCode);

        var replays = await WithUserAsync(factory, Owner, (db, userId) => db.GameReplays.AsNoTracking().Where(replay => replay.UserId == userId).OrderBy(replay => replay.GameId).Select(replay => new { replay.GameId, replay.Notes }).ToListAsync());
        Assert.Equal([new { GameId = ids[0], Notes = (string?)"twin 0" }, new { GameId = ids[1], Notes = (string?)"twin 1" }], replays);
    }

    [Theory]
    [InlineData("/api/DataExport/full")]
    [InlineData("/api/DataExport/selective-games-import")]
    public async Task A_play_with_name_containing_a_comma_is_not_split_apart(string route)
    {
        var client = await ClientAsync(factory, "Commas");
        const string csv = "Type,Name,Color,IsActive,SortOrder,Status,PlayWith\n"
            + "Status,Doing,#1,True,1,,\n"
            + "PlayWith,\"Smith, John\",#1,True,1,,\n"
            + "PlayWith,Solo,#1,True,2,,\n"
            + "Game,Comma game,,,,Doing,\"Solo, Smith, John\"\n";
        await WithUserAsync(factory, "Commas", async (db, userId) =>
        {
            db.GamePlayWiths.AddRange(new GamePlayWith { UserId = userId, Name = "Smith, John" }, new GamePlayWith { UserId = userId, Name = "Solo" });
            db.GameStatuses.Add(new GameStatus { UserId = userId, Name = "Doing" });
            return await db.SaveChangesAsync();
        });
        using var form = new MultipartFormDataContent { { new ByteArrayContent(System.Text.Encoding.UTF8.GetBytes(csv)), "csvFile", "commas.csv" } };

        var response = await client.PostImportAsync(route, form);

        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        var names = await WithUserAsync(factory, "Commas", (db, userId) => db.GamePlayWithMappings.Where(mapping => mapping.Game.UserId == userId).Select(mapping => mapping.PlayWith.Name).ToListAsync());
        Assert.Equal(["Smith, John", "Solo"], names.Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData("/api/DataExport/full")]
    [InlineData("/api/DataExport/selective-games-import")]
    public async Task An_empty_cell_is_stored_as_no_value(string route)
    {
        var client = await ClientAsync(factory, "Blanks");
        const string csv = "Type,Name,Color,IsActive,SortOrder,Status,Released,Started,Finished,Comment\n"
            + "Status,Doing,#1,True,1,,,,,\n"
            + "Game,Blank game,,,,Doing,,,,\n";
        await WithUserAsync(factory, "Blanks", async (db, userId) =>
        {
            db.GameStatuses.Add(new GameStatus { UserId = userId, Name = "Doing" });
            return await db.SaveChangesAsync();
        });
        using var form = new MultipartFormDataContent { { new ByteArrayContent(System.Text.Encoding.UTF8.GetBytes(csv)), "csvFile", "blanks.csv" } };

        var response = await client.PostImportAsync(route, form);

        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        var game = await WithUserAsync(factory, "Blanks", (db, userId) => db.Games.AsNoTracking().SingleAsync(item => item.UserId == userId));
        Assert.Equal([null, null, null, null], new[] { game.Released, game.Started, game.Finished, game.Comment });
    }

    [Fact]
    public async Task A_view_becomes_a_playlist_and_inactive_catalog_values_stay_that_way()
    {
        var client = await ClientAsync(factory, Owner);

        Assert.Equal(HttpStatusCode.OK, (await ImportAsync(client, Head + Catalog + "View,Hidden,,,,,,,,,,,False,\n")).StatusCode);

        Assert.Equal(0, await CountAsync((db, id) => db.GameViews.CountAsync(view => view.UserId == id)));
        Assert.Equal(1, await CountAsync((db, id) => db.Playlists.CountAsync(list => list.UserId == id && list.Name == "Hidden" && list.IsAutomatic)));
        Assert.Equal(1, await CountAsync((db, id) => db.GameStatuses.CountAsync(status => status.UserId == id && !status.IsActive)));
    }

    [Theory]
    [InlineData("Game,No status,,,,,,Missing,,,,,,\n")]
    [InlineData("Replay,Unknown game,,,,,,Again,,,,,,\n")]
    [InlineData("Platform,Bad,#1,not-a-boolean,0,,,,,,,,,\n")]
    [InlineData("Game,Broken,,,,,,Doing,,,,\"unterminated")]
    public async Task One_bad_row_leaves_the_library_exactly_as_it_was(string bad)
    {
        var client = await ClientAsync(factory, Owner);
        var before = await DescribeAsync(factory, Owner);

        var response = await ImportAsync(client, Head + Catalog + "Game,Good,,,,,,Doing,,,,,,\n" + bad);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.DoesNotContain("SQLite", await response.Content.ReadAsStringAsync());
        Assert.Equal(before, await DescribeAsync(factory, Owner));
    }

    private Task<int> CountAsync(Func<GamesDbContext, int, Task<int>> count) => WithUserAsync(factory, Owner, count);

    private static async Task<HttpResponseMessage> ImportAsync(HttpClient client, string csv)
    {
        using var form = new MultipartFormDataContent { { new ByteArrayContent(Encoding.UTF8.GetBytes(csv)), "csvFile", "old.csv" } };
        return await client.PostImportAsync("/api/DataExport/full", form);
    }
}
