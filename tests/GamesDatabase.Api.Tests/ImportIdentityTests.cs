using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using GamesDatabase.Api.Domain.Entities;
using GamesDatabase.Api.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace GamesDatabase.Api.Tests;

/// <summary>Which stored game an imported row belongs to. Synthetic data; every test has its own database.</summary>
public sealed class ImportIdentityTests : IDisposable
{
    private const string Title = "lily's world XD";
    private const int AppId = 3195580;
    private readonly GamesDatabaseApiFactory factory = new();

    public void Dispose() => factory.Dispose();

    [Fact]
    public async Task Full_restore_keeps_two_same_titled_games_apart_and_is_repeatable()
    {
        var source = await ClientAsync("HouseholdUserA");
        await AddAsync("HouseholdUserA", (Title, null, "typed by hand"), (Title, AppId, "from Steam"));
        var csv = await source.GetStringAsync("/api/DataExport/full");
        var target = await ClientAsync("HouseholdUserB");

        await ImportFullAsync(target, csv);
        Assert.Equal([(null, "typed by hand"), (AppId, "from Steam")], await TitledAsync("HouseholdUserB"));
        await ImportFullAsync(target, csv);
        Assert.Equal([(null, "typed by hand"), (AppId, "from Steam")], await TitledAsync("HouseholdUserB"));
        // The other account was only read.
        Assert.Equal([(null, "typed by hand"), (AppId, "from Steam")], await TitledAsync("HouseholdUserA"));
    }

    [Fact]
    public async Task A_different_app_id_is_another_edition_and_is_never_overwritten()
    {
        var client = await ClientAsync("HouseholdUserA");
        await AddAsync("HouseholdUserA", (Title, 100, "kept"));

        await ImportFullAsync(client, $"Type,Name,Status,Comment,SteamAppId\nGame,{Title},Backlog A,new edition,200\n");

        Assert.Equal([(100, "kept"), (200, "new edition")], await TitledAsync("HouseholdUserA"));
    }

    [Theory]
    [InlineData("/api/DataExport/full")]
    [InlineData("/api/DataExport/selective-games-import")]
    public async Task The_same_app_id_updates_that_game_even_when_the_title_differs(string route)
    {
        var client = await ClientAsync("HouseholdUserA");
        await AddAsync("HouseholdUserA", (Title, AppId, "before"));

        await ImportAsync(client, route, $"Type,Name,Status,Comment,SteamAppId\nGame,Lily’s World XD,Backlog A,after,{AppId}\n");

        Assert.Equal([(AppId, "after")], await ByAppIdAsync("HouseholdUserA", AppId));
        Assert.Equal(2, await CountAsync("HouseholdUserA")); // the seeded game and this one
    }

    [Fact]
    public async Task Selective_import_picks_the_row_with_the_same_app_id()
    {
        var client = await ClientAsync("HouseholdUserA");
        await AddAsync("HouseholdUserA", (Title, null, "typed by hand"), (Title, AppId, "from Steam"));

        await ImportAsync(client, "/api/DataExport/selective-games-import", $"Type,Name,Status,Comment,SteamAppId\nGame,{Title},Backlog A,updated,{AppId}\n");

        Assert.Equal([(null, "typed by hand"), (AppId, "updated")], await TitledAsync("HouseholdUserA"));
    }

    [Fact]
    public async Task Titles_that_differ_in_punctuation_or_sequel_number_are_never_merged()
    {
        var client = await ClientAsync("HouseholdUserA");
        await AddAsync("HouseholdUserA", ("Dragon's Dogma", null, "first"));

        await ImportFullAsync(client, "Type,Name,Status\nGame,Dragons Dogma,Backlog A\nGame,Dragon's Dogma 2,Backlog A\n");

        Assert.Equal(4, await CountAsync("HouseholdUserA"));
    }

    [Fact]
    public async Task Title_case_is_ignored_beyond_ascii()
    {
        var client = await ClientAsync("HouseholdUserA");
        await AddAsync("HouseholdUserA", ("Pokémon Étude", null, "before"));

        await ImportFullAsync(client, "Type,Name,Status,Comment\nGame,POKÉMON ÉTUDE,Backlog A,after\n");

        Assert.Equal(2, await CountAsync("HouseholdUserA"));
    }

    [Fact]
    public async Task Two_simultaneous_imports_of_one_file_create_each_game_once()
    {
        var client = await ClientAsync("HouseholdUserA");
        var csv = "Type,Name,Status\n" + string.Concat(Enumerable.Range(1, 40).Select(index => $"Game,Race {index},Backlog A\n"));

        async Task<HttpStatusCode> ImportAsync()
        {
            using var form = new MultipartFormDataContent { { new StringContent(csv, System.Text.Encoding.UTF8, "text/csv"), "csvFile", "library.csv" } };
            return (await client.PostImportAsync("/api/DataExport/full", form)).StatusCode;
        }
        var answers = await Task.WhenAll(ImportAsync(), ImportAsync());

        // The second may find the library changed under its summary; it never writes the games again.
        Assert.Contains(HttpStatusCode.OK, answers);
        Assert.All(answers, answer => Assert.Contains(answer, new[] { HttpStatusCode.OK, HttpStatusCode.Conflict }));
        Assert.Equal(41, await CountAsync("HouseholdUserA"));
    }

    [Theory]
    [InlineData("/api/DataExport/full")]
    [InlineData("/api/DataExport/selective-games-import")]
    public async Task A_file_without_steam_columns_keeps_the_link(string route)
    {
        var client = await ClientAsync("HouseholdUserA");
        await AddAsync("HouseholdUserA", (Title, AppId, "before"));

        await ImportAsync(client, route, $"Type,Name,Status,Comment\nGame,{Title},Backlog A,after\n");

        Assert.Equal([(AppId, "after")], await TitledAsync("HouseholdUserA"));
    }

    [Fact]
    public async Task Replays_history_and_playlists_stay_with_their_own_same_titled_game()
    {
        var source = await ClientAsync("HouseholdUserA");
        await AddAsync("HouseholdUserA", (Title, null, "typed by hand"), (Title, AppId, "from Steam"));
        await WithUserAsync("HouseholdUserA", async (db, userId) =>
        {
            var games = await db.Games.Where(game => game.UserId == userId && game.Name == Title).OrderBy(game => game.SteamAppId).ToListAsync();
            var type = await db.GameReplayTypes.FirstOrDefaultAsync(item => item.UserId == userId)
                ?? db.GameReplayTypes.Add(new GameReplayType { UserId = userId, Name = "Replay", IsDefault = true }).Entity;
            await db.SaveChangesAsync();
            foreach (var (game, index) in games.Select((game, index) => (game, index)))
            {
                db.GameReplays.Add(new GameReplay { UserId = userId, GameId = game.Id, ReplayTypeId = type.Id, Started = $"2026-0{index + 1}-01", Notes = game.Comment });
                db.GameHistoryEntries.Add(new GameHistoryEntry { UserId = userId, GameId = game.Id, GameName = Title, ActionType = "Updated", Field = "Comment", NewValue = game.Comment, ChangedAt = new DateTime(2026, index + 1, 2, 0, 0, 0, DateTimeKind.Utc) });
            }
            db.Playlists.Add(new Playlist { UserId = userId, Name = "Both", Items = games.Select((game, index) => new PlaylistItem { GameId = game.Id, Position = index }).ToList() });
            return await db.SaveChangesAsync();
        });
        var csv = await source.GetStringAsync("/api/DataExport/full");
        var target = await ClientAsync("HouseholdUserB");

        await ImportFullAsync(target, csv);

        await WithUserAsync("HouseholdUserB", async (db, userId) =>
        {
            var replays = await db.GameReplays.Where(replay => replay.UserId == userId).Select(replay => new { replay.Notes, replay.Game.Comment }).ToListAsync();
            Assert.Equal(2, replays.Count);
            Assert.All(replays, replay => Assert.Equal(replay.Notes, replay.Comment));
            var history = await db.GameHistoryEntries.Where(entry => entry.UserId == userId && entry.Field == "Comment" && entry.GameName == Title && entry.ChangedAt.Day == 2)
                .Select(entry => new { entry.NewValue, entry.Game!.Comment }).ToListAsync();
            Assert.Equal(2, history.Count);
            Assert.All(history, entry => Assert.Equal(entry.NewValue, entry.Comment));
            Assert.Equal(["typed by hand", "from Steam"], await db.PlaylistItems.Where(item => item.Playlist.UserId == userId && item.Playlist.Name == "Both")
                .OrderBy(item => item.Position).Select(item => item.Game.Comment!).ToListAsync());
            return 0;
        });
    }

    private static Task ImportFullAsync(HttpClient client, string csv) => ImportAsync(client, "/api/DataExport/full", csv);

    private static async Task ImportAsync(HttpClient client, string route, string csv)
    {
        using var form = new MultipartFormDataContent();
        if (route.EndsWith("/full"))
            form.Add(new StringContent(csv, System.Text.Encoding.UTF8, "text/csv"), "csvFile", "library.csv");
        else
        {
            form.Add(new StringContent(csv), "csvText");
            form.Add(new StringContent("{}"), "configJson");
        }
        (await client.PostImportAsync(route, form)).EnsureSuccessStatusCode();
    }

    private async Task<HttpClient> ClientAsync(string username)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await factory.CreateWebTokenAsync(username));
        return client;
    }

    private async Task<T> WithUserAsync<T>(string username, Func<GamesDbContext, int, Task<T>> action)
    {
        await factory.EnsureSeededAsync();
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<GamesDbContext>();
        return await action(db, (await db.Users.SingleAsync(user => user.Username == username)).Id);
    }

    private Task<int> AddAsync(string username, params (string Name, int? AppId, string Comment)[] games) => WithUserAsync(username, async (db, userId) =>
    {
        var statusId = (await db.GameStatuses.FirstAsync(status => status.UserId == userId)).Id;
        db.Games.AddRange(games.Select(game => new Game { UserId = userId, StatusId = statusId, Name = game.Name, SteamAppId = game.AppId, Comment = game.Comment }));
        return await db.SaveChangesAsync();
    });

    private Task<List<(int?, string?)>> TitledAsync(string username) => WithUserAsync(username, async (db, userId) =>
        (await db.Games.Where(game => game.UserId == userId && game.Name == Title).ToListAsync())
            .OrderBy(game => game.SteamAppId).Select(game => (game.SteamAppId, game.Comment)).ToList());

    private Task<List<(int?, string?)>> ByAppIdAsync(string username, int appId) => WithUserAsync(username, async (db, userId) =>
        (await db.Games.Where(game => game.UserId == userId && game.SteamAppId == appId).ToListAsync())
            .Select(game => (game.SteamAppId, game.Comment)).ToList());

    private Task<int> CountAsync(string username) => WithUserAsync(username, (db, userId) => db.Games.CountAsync(game => game.UserId == userId));
}
