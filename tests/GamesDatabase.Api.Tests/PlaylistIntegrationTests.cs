using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using GamesDatabase.Api.Application.Interfaces;
using GamesDatabase.Api.Contracts;
using GamesDatabase.Api.Domain.Entities;
using GamesDatabase.Api.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace GamesDatabase.Api.Tests;

public sealed class PlaylistIntegrationTests : IClassFixture<GamesDatabaseApiFactory>
{
    private readonly GamesDatabaseApiFactory factory;

    public PlaylistIntegrationTests(GamesDatabaseApiFactory factory)
    {
        this.factory = factory;
    }

    [Fact]
    public async Task Playlist_Uses_first_game_images_and_reorders_playlists_and_items()
    {
        var client = await CreateClientAsync("HouseholdUserA");
        var gameA = await GetGameAsync(client, factory.UserAGameId);
        gameA.Hero = "https://images.test/game-a-hero.jpg";
        gameA.Cover = "https://images.test/game-a-cover.jpg";
        gameA.Logo = "https://images.test/game-a-logo.png";
        await client.PutAsJsonAsync($"/api/games/{gameA.Id}", new { hero = gameA.Hero, cover = gameA.Cover, logo = gameA.Logo });

        var secondGame = await CreateGameAsync(client, "Game C");
        var playlist = await CreatePlaylistAsync(client, "Pokemon order");
        var secondPlaylist = await CreatePlaylistAsync(client, "Yakuza order");

        var firstAdded = await client.PostAsJsonAsync($"/api/playlists/{playlist.Id}/items", new AddPlaylistItemDto { GameId = gameA.Id });
        firstAdded.EnsureSuccessStatusCode();
        var secondAdded = await client.PostAsJsonAsync($"/api/playlists/{playlist.Id}/items", new AddPlaylistItemDto { GameId = secondGame.Id });
        secondAdded.EnsureSuccessStatusCode();

        var detail = await client.GetFromJsonAsync<PlaylistDto>($"/api/playlists/{playlist.Id}");
        Assert.NotNull(detail);
        Assert.Equal(gameA.Hero, detail.HeroUrl);
        Assert.Equal(gameA.Cover, detail.CoverUrl);
        Assert.Equal(gameA.Logo, detail.LogoUrl);
        Assert.Null(detail.HeroUrlOverride);

        var itemIds = detail.Items.Select(item => item.Id).ToList();
        var reorderItems = await client.PostAsJsonAsync($"/api/playlists/{playlist.Id}/items/reorder", new ReorderPlaylistItemsDto { OrderedIds = itemIds.AsEnumerable().Reverse().ToList() });
        reorderItems.EnsureSuccessStatusCode();

        var playlists = await client.GetFromJsonAsync<List<PlaylistSummaryDto>>("/api/playlists");
        Assert.NotNull(playlists);
        var playlistIds = playlists.Select(item => item.Id).ToList();
        var reorderPlaylists = await client.PostAsJsonAsync("/api/playlists/reorder", new ReorderPlaylistsDto { OrderedIds = playlistIds.AsEnumerable().Reverse().ToList() });
        reorderPlaylists.EnsureSuccessStatusCode();

        var reorderedDetail = await client.GetFromJsonAsync<PlaylistDto>($"/api/playlists/{playlist.Id}");
        Assert.Equal(secondGame.Id, Assert.Single(reorderedDetail!.Items.Take(1)).GameId);
    }

    [Theory]
    [InlineData("any")]
    [InlineData("all")]
    public async Task Library_filters_by_the_dates_of_the_replays(string mode)
    {
        var client = await CreateClientAsync("HouseholdUserA");
        var inside = await CreateGameAsync(client, $"Replay dates {mode} inside");
        var outside = await CreateGameAsync(client, $"Replay dates {mode} outside");
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<GamesDbContext>();
            var userId = await db.Games.Where(game => game.Id == inside.Id).Select(game => game.UserId).SingleAsync();
            var type = new GameReplayType { Name = $"Replay dates {mode}", UserId = userId, Color = "#ffffff" };
            db.GameReplays.AddRange(
                new GameReplay { GameId = inside.Id, UserId = userId, ReplayType = type, Started = "2024-02-01", Finished = "2024-03-01" },
                new GameReplay { GameId = outside.Id, UserId = userId, ReplayType = type, Started = "2021-02-01", Finished = "2021-03-01" });
            await db.SaveChangesAsync();
        }

        using var response = await client.GetAsync($"/api/games?search=Replay dates {mode}&replayMatchMode={mode}&replayStartedFrom=2024-01-01&replayStartedTo=2024-12-31&replayFinishedFrom=2024-01-01&replayFinishedTo=2024-12-31");
        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains(inside.Name, body);
        Assert.DoesNotContain(outside.Name, body);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Library_shows_a_playlist_in_its_order_with_the_other_filters_and_pages(bool automatic)
    {
        var client = await CreateClientAsync("HouseholdUserA");
        var prefix = $"Library list {automatic}";
        var games = new List<GameDto>();
        foreach (var name in new[] { "B", "C", "A" }) games.Add(await CreateGameAsync(client, $"{prefix} {name}"));
        await CreateGameAsync(client, $"Not in it {automatic}");
        var created = await client.PostAsJsonAsync("/api/playlists", new PlaylistCreateDto
        {
            Name = prefix,
            IsAutomatic = automatic,
            Rules = automatic ? new PlaylistRulesDto { Search = prefix, OrderedGameIds = games.Select(game => game.Id).ToList() } : null
        });
        created.EnsureSuccessStatusCode();
        var id = (await created.Content.ReadFromJsonAsync<PlaylistDto>())!.Id;
        if (!automatic)
            (await client.PostAsJsonAsync($"/api/playlists/{id}/items/batch", new PlaylistGamesDto { GameIds = games.Select(game => game.Id).ToList() })).EnsureSuccessStatusCode();

        async Task<(int Total, string Names)> Read(string query)
        {
            var page = await client.GetFromJsonAsync<GamesDatabase.Api.Common.PagedResult<GameDto>>($"/api/games?playlistId={id}&{query}");
            return (page!.TotalCount, string.Concat(page.Data.Select(game => game.Name[^1])));
        }
        Assert.Equal((3, "BCA"), await Read("sortBy=playlist&pageSize=50"));
        Assert.Equal((3, "ACB"), await Read("sortBy=playlist&sortDescending=true&pageSize=50"));
        Assert.Equal((3, "A"), await Read("sortBy=playlist&pageSize=2&page=2"));
        Assert.Equal((3, "ABC"), await Read("sortBy=name&pageSize=50"));
        Assert.Equal((1, "C"), await Read($"sortBy=playlist&pageSize=50&search={Uri.EscapeDataString(prefix + " C")}"));

        var other = await CreateClientAsync("HouseholdUserB");
        Assert.Equal(HttpStatusCode.NotFound, (await other.GetAsync($"/api/games?playlistId={id}")).StatusCode);
    }

    [Fact]
    public async Task Automatic_playlist_summary_preview_and_detail_agree_on_order_count_and_artwork()
    {
        var client = await CreateClientAsync("HouseholdUserA");
        foreach (var (name, grade) in new[] { ("Tie alpha", 70), ("Tie beta", 90), ("Tie gamma", 70), ("Tie delta", 90) })
        {
            var game = await CreateGameAsync(client, name);
            (await client.PutAsJsonAsync($"/api/games/{game.Id}", new { grade, cover = $"https://images.test/{game.Id}.jpg" })).EnsureSuccessStatusCode();
        }
        var created = await client.PostAsJsonAsync("/api/playlists", new { name = "Ties", isAutomatic = true, maxLength = 3, rules = new { sortBy = "grade", sortDescending = true, search = "Tie " } });
        created.EnsureSuccessStatusCode();
        var id = (await created.Content.ReadFromJsonAsync<PlaylistDto>())!.Id;

        var detail = (await client.GetFromJsonAsync<PlaylistDto>($"/api/playlists/{id}"))!;
        var summary = (await client.GetFromJsonAsync<List<PlaylistSummaryDto>>("/api/playlists"))!.Single(item => item.Id == id);
        var response = await client.PostAsJsonAsync("/api/home/rows/resolve", new { rows = new[] { new { id = "ties", source = new { kind = "playlist", playlistId = id }, presentation = "covers", previewCount = 2, enabled = true } } });
        response.EnsureSuccessStatusCode();
        var row = Assert.Single((await response.Content.ReadFromJsonAsync<List<HomeRowResultDto>>())!);

        Assert.Equal(3, detail.Items.Count);
        // Equal grades go by name, also when sorted descending.
        Assert.Equal(new[] { "Tie beta", "Tie delta", "Tie alpha" }, detail.Items.Select(item => item.Game.Name));
        Assert.Equal(detail.GameCount, summary.GameCount);
        Assert.Equal(detail.CoverUrl, summary.CoverUrl);
        Assert.Equal(3, row.TotalMatches);
        Assert.Equal(detail.Items.Take(2).Select(item => item.GameId), row.Items.Select(game => game.Id));

        // The shelves bring every list with its first games in the same order, each game only once.
        await CreatePlaylistAsync(client, "Empty shelf");
        var shelves = (await client.GetFromJsonAsync<PlaylistShelvesDto>("/api/playlists/shelves?preview=2"))!;
        var shelf = shelves.Shelves.Single(item => item.Playlist.Id == id);
        Assert.Equal(detail.Items.Take(2).Select(item => item.GameId), shelf.GameIds);
        Assert.Equal(3, shelf.Playlist.GameCount);
        Assert.Empty(shelves.Shelves.Single(item => item.Playlist.Name == "Empty shelf").GameIds);
        Assert.Equal(shelves.Shelves.SelectMany(item => item.GameIds).Distinct().Order(), shelves.Games.Select(game => game.Id).Order());
        Assert.Empty((await (await CreateClientAsync("HouseholdUserB")).GetFromJsonAsync<PlaylistShelvesDto>("/api/playlists/shelves"))!.Shelves);
    }

    [Fact]
    public async Task Several_games_are_added_in_order_and_removed_together()
    {
        var client = await CreateClientAsync("HouseholdUserA");
        var games = new List<GameDto>();
        foreach (var name in new[] { "Batch one", "Batch two", "Batch three", "Batch four" }) games.Add(await CreateGameAsync(client, name));
        var ids = games.Select(game => game.Id).ToArray();
        var playlist = await CreatePlaylistAsync(client, "Batch list");
        Task<HttpResponseMessage> Send(string action, params int[] gameIds) => client.PostAsJsonAsync($"/api/playlists/{playlist.Id}/items/{action}", new { gameIds });
        async Task<PlaylistDto> Read() => (await client.GetFromJsonAsync<PlaylistDto>($"/api/playlists/{playlist.Id}"))!;

        (await Send("batch", ids[1])).EnsureSuccessStatusCode();
        // One is already there: it keeps its place and the others follow in the order asked for.
        (await Send("batch", ids[3], ids[1], ids[0])).EnsureSuccessStatusCode();
        Assert.Equal(new[] { ids[1], ids[3], ids[0] }, (await Read()).Items.Select(item => item.GameId));

        // All or nothing: over the limit, someone else's game and repeated games change nothing.
        (await client.PutAsJsonAsync($"/api/playlists/{playlist.Id}", new { maxLength = 3 })).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.BadRequest, (await Send("batch", ids[2])).StatusCode);
        (await client.PutAsJsonAsync($"/api/playlists/{playlist.Id}", new { maxLength = (int?)null })).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.NotFound, (await Send("batch", ids[2], factory.UserBGameId)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Send("batch", ids[2], ids[2])).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Send("batch")).StatusCode);
        Assert.Equal(3, (await Read()).Items.Count);

        (await Send("remove", ids[1], ids[0])).EnsureSuccessStatusCode();
        var left = Assert.Single((await Read()).Items);
        Assert.Equal((ids[3], 0), (left.GameId, left.Position));
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync($"/api/games/{ids[1]}")).StatusCode);

        var other = await CreateClientAsync("HouseholdUserB");
        foreach (var action in new[] { "batch", "remove" })
            Assert.Equal(HttpStatusCode.NotFound, (await other.PostAsJsonAsync($"/api/playlists/{playlist.Id}/items/{action}", new { gameIds = new[] { factory.UserBGameId } })).StatusCode);
    }

    [Fact]
    public async Task Removing_several_games_from_an_automatic_playlist_excludes_them()
    {
        var client = await CreateClientAsync("HouseholdUserA");
        var games = new List<GameDto>();
        foreach (var name in new[] { "Autobatch one", "Autobatch two", "Autobatch three" }) games.Add(await CreateGameAsync(client, name));
        var created = await client.PostAsJsonAsync("/api/playlists", new { name = "Autobatch list", isAutomatic = true, rules = new { search = "Autobatch" } });
        var id = (await created.Content.ReadFromJsonAsync<PlaylistDto>())!.Id;

        (await client.PostAsJsonAsync($"/api/playlists/{id}/items/remove", new { gameIds = new[] { games[0].Id, games[2].Id } })).EnsureSuccessStatusCode();

        Assert.Equal(games[1].Id, Assert.Single((await client.GetFromJsonAsync<PlaylistDto>($"/api/playlists/{id}"))!.Items).GameId);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync($"/api/playlists/{id}/items/batch", new { gameIds = new[] { games[0].Id } })).StatusCode);
    }

    [Fact]
    public async Task Playlist_capacity_blocks_addition_preserves_items_and_can_be_cleared()
    {
        var client = await CreateClientAsync("HouseholdUserA");
        var first = await CreateGameAsync(client, "Capacity first");
        var second = await CreateGameAsync(client, "Capacity second");
        var third = await CreateGameAsync(client, "Capacity third");
        var playlist = await CreatePlaylistAsync(client, "Capacity test");
        Assert.Null(playlist.MaxLength);
        (await client.PostAsJsonAsync($"/api/playlists/{playlist.Id}/items", new { gameId = first.Id })).EnsureSuccessStatusCode();
        (await client.PostAsJsonAsync($"/api/playlists/{playlist.Id}/items", new { gameId = second.Id })).EnsureSuccessStatusCode();
        (await client.PutAsJsonAsync($"/api/playlists/{playlist.Id}", new { maxLength = 1 })).EnsureSuccessStatusCode();
        Assert.Equal(2, (await client.GetFromJsonAsync<PlaylistDto>($"/api/playlists/{playlist.Id}"))!.Items.Count);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync($"/api/playlists/{playlist.Id}/items", new { gameId = third.Id })).StatusCode);
        (await client.PutAsJsonAsync($"/api/playlists/{playlist.Id}", new { name = "Capacity renamed" })).EnsureSuccessStatusCode();
        Assert.Equal(1, (await client.GetFromJsonAsync<PlaylistDto>($"/api/playlists/{playlist.Id}"))!.MaxLength);
        var transfer = await client.GetFromJsonAsync<PlaylistTransferDto>($"/api/playlists/{playlist.Id}/export");
        Assert.Equal(1, transfer!.MaxLength);
        (await client.PutAsJsonAsync($"/api/playlists/{playlist.Id}", new { maxLength = (int?)null })).EnsureSuccessStatusCode();
        (await client.PostAsJsonAsync($"/api/playlists/{playlist.Id}/items", new { gameId = third.Id })).EnsureSuccessStatusCode();
        Assert.Null((await client.GetFromJsonAsync<PlaylistDto>($"/api/playlists/{playlist.Id}"))!.MaxLength);
    }

    [Fact]
    public async Task Playlist_includes_steam_achievement_stats_on_every_detail_request()
    {
        var client = await CreateClientAsync("HouseholdUserA");
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var context = scope.ServiceProvider.GetRequiredService<GamesDbContext>();
            var game = await context.Games.SingleAsync(item => item.Id == factory.UserAGameId);
            context.SteamAchievements.AddRange(
                new SteamAchievement { UserId = game.UserId, GameId = game.Id, SteamAppId = 100, ApiName = "achievement-one", DisplayName = "Achievement One", Achieved = true },
                new SteamAchievement { UserId = game.UserId, GameId = game.Id, SteamAppId = 100, ApiName = "achievement-two", DisplayName = "Achievement Two", Achieved = true },
                new SteamAchievement { UserId = game.UserId, GameId = game.Id, SteamAppId = 100, ApiName = "achievement-three", DisplayName = "Achievement Three", Achieved = false });
            await context.SaveChangesAsync();
        }

        var playlist = await CreatePlaylistAsync(client, "Achievement stats");
        (await client.PostAsJsonAsync($"/api/playlists/{playlist.Id}/items", new AddPlaylistItemDto { GameId = factory.UserAGameId })).EnsureSuccessStatusCode();

        var firstRequest = await client.GetFromJsonAsync<PlaylistDto>($"/api/playlists/{playlist.Id}");
        var firstGame = Assert.Single(firstRequest!.Items).Game;
        Assert.Equal(2, firstGame.SteamAchievementsUnlocked);
        Assert.Equal(3, firstGame.SteamAchievementsTotal);

        var refreshedRequest = await client.GetFromJsonAsync<PlaylistDto>($"/api/playlists/{playlist.Id}");
        var refreshedGame = Assert.Single(refreshedRequest!.Items).Game;
        Assert.Equal(firstGame.SteamAchievementsUnlocked, refreshedGame.SteamAchievementsUnlocked);
        Assert.Equal(firstGame.SteamAchievementsTotal, refreshedGame.SteamAchievementsTotal);
    }

    [Fact]
    public async Task Playlist_cannot_reference_another_users_game_or_playlist()
    {
        var owner = await CreateClientAsync("HouseholdUserA");
        var other = await CreateClientAsync("HouseholdUserB");
        var playlist = await CreatePlaylistAsync(owner, "Private order");

        var foreignGame = await other.GetFromJsonAsync<GameDto>($"/api/games/{factory.UserBGameId}");
        var response = await owner.PostAsJsonAsync($"/api/playlists/{playlist.Id}/items", new AddPlaylistItemDto { GameId = foreignGame!.Id });

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await other.GetAsync($"/api/playlists/{playlist.Id}")).StatusCode);
    }

    [Fact]
    public async Task Automatic_playlist_preserves_score_order_and_supports_story_order()
    {
        var client = await CreateClientAsync("HouseholdUserA");
        var lowScoreGame = await CreateGameAsync(client, "Sort test low");
        var highScoreGame = await CreateGameAsync(client, "Sort test high");

        (await client.PutAsJsonAsync($"/api/games/{lowScoreGame.Id}", new { critic = 80, story = 20 })).EnsureSuccessStatusCode();
        (await client.PutAsJsonAsync($"/api/games/{highScoreGame.Id}", new { critic = 80, story = 1 })).EnsureSuccessStatusCode();
        lowScoreGame = await GetGameAsync(client, lowScoreGame.Id);
        highScoreGame = await GetGameAsync(client, highScoreGame.Id);
        Assert.True(lowScoreGame.Score < highScoreGame.Score, $"Expected low score game to sort first, got {lowScoreGame.Score} and {highScoreGame.Score}.");

        var playlistResponse = await client.PostAsJsonAsync("/api/playlists", new PlaylistCreateDto
        {
            Name = "Automatic sorting",
            IsAutomatic = true,
            Rules = new PlaylistRulesDto
            {
                StatusIds = [factory.UserAInitialStatusId],
                Search = "Sort test",
                SortBy = "Score"
            }
        });
        playlistResponse.EnsureSuccessStatusCode();
        var playlist = (await playlistResponse.Content.ReadFromJsonAsync<PlaylistDto>())!;

        var scoreOrdered = await client.GetFromJsonAsync<PlaylistDto>($"/api/playlists/{playlist.Id}");
        Assert.Equal(lowScoreGame.Id, scoreOrdered!.Items[0].GameId);

        playlist.Rules!.SortBy = "Story";
        var update = await client.PutAsJsonAsync($"/api/playlists/{playlist.Id}", new PlaylistUpdateDto { Rules = playlist.Rules });
        update.EnsureSuccessStatusCode();

        var storyOrdered = await client.GetFromJsonAsync<PlaylistDto>($"/api/playlists/{playlist.Id}");
        Assert.Equal(highScoreGame.Id, storyOrdered!.Items[0].GameId);
    }

    [Fact]
    public async Task Full_csv_export_contains_playlists_and_old_csv_import_remains_compatible()
    {
        var client = await CreateClientAsync("HouseholdUserA");
        var playlist = await CreatePlaylistAsync(client, "Backup order");
        (await client.PostAsJsonAsync($"/api/playlists/{playlist.Id}/items", new AddPlaylistItemDto { GameId = factory.UserAGameId })).EnsureSuccessStatusCode();

        var export = await client.GetAsync("/api/DataExport/full");
        export.EnsureSuccessStatusCode();
        var csv = await export.Content.ReadAsStringAsync();
        Assert.Contains("Playlist", csv, StringComparison.Ordinal);
        Assert.Contains("PlaylistItem", csv, StringComparison.Ordinal);
        Assert.Contains(factory.UserAGameId.ToString(), csv, StringComparison.Ordinal);

        using var oldCsv = new MultipartFormDataContent();
        oldCsv.Add(new StringContent("Type,Name\nPlatform,Legacy platform\n", Encoding.UTF8, "text/csv"), "csvFile", "legacy.csv");
        var import = await client.PostImportAsync("/api/DataExport/full", oldCsv);
        Assert.Equal(HttpStatusCode.OK, import.StatusCode);
    }

    [Fact]
    public async Task Playlist_json_transfer_supports_exact_names_and_internal_ids()
    {
        var client = await CreateClientAsync("HouseholdUserA");
        var source = await CreatePlaylistAsync(client, "JSON source");
        (await client.PostAsJsonAsync($"/api/playlists/{source.Id}/items", new AddPlaylistItemDto { GameId = factory.UserAGameId })).EnsureSuccessStatusCode();

        var byName = await client.GetFromJsonAsync<PlaylistTransferDto>($"/api/playlists/{source.Id}/export?reference=Name");
        Assert.Null(Assert.Single(byName!.Games).GameId);
        Assert.Equal("Game A", byName.Games[0].Name);

        byName.Name = "JSON imported by name";
        byName.Games[0].GameId = null;
        var importedByName = await client.PostAsJsonAsync("/api/playlists/import", byName);
        importedByName.EnsureSuccessStatusCode();

        var byId = await client.GetFromJsonAsync<PlaylistTransferDto>($"/api/playlists/{source.Id}/export?reference=Id");
        byId!.Name = "JSON imported by id";
        var importedById = await client.PostAsJsonAsync("/api/playlists/import", byId);
        importedById.EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task Automatic_playlist_json_exports_the_visible_games_in_order_and_imports_as_manual()
    {
        var client = await CreateClientAsync("HouseholdUserA");
        var first = await CreateGameAsync(client, "Snapshot A");
        var second = await CreateGameAsync(client, "Snapshot B");
        var overCapacity = await CreateGameAsync(client, "Snapshot C");
        var excluded = await CreateGameAsync(client, "Snapshot D");
        var created = await client.PostAsJsonAsync("/api/playlists", new PlaylistCreateDto
        {
            Name = "Automatic snapshot",
            IsAutomatic = true,
            MaxLength = 2,
            Rules = new PlaylistRulesDto
            {
                Search = "Snapshot",
                SortBy = "Name",
                OrderedGameIds = [excluded.Id, second.Id, first.Id, overCapacity.Id],
                ExcludedGameIds = [excluded.Id]
            }
        });
        created.EnsureSuccessStatusCode();
        var source = (await created.Content.ReadFromJsonAsync<PlaylistDto>())!;

        var byId = (await client.GetFromJsonAsync<PlaylistTransferDto>($"/api/playlists/{source.Id}/export?reference=Id"))!;
        Assert.Equal(new int?[] { second.Id, first.Id }, byId.Games.Select(game => game.GameId));
        var byName = (await client.GetFromJsonAsync<PlaylistTransferDto>($"/api/playlists/{source.Id}/export?reference=Name"))!;
        Assert.Equal(new[] { second.Name, first.Name }, byName.Games.Select(game => game.Name));

        byName.Name = "Manual snapshot";
        var imported = await client.PostAsJsonAsync("/api/playlists/import", byName);
        imported.EnsureSuccessStatusCode();
        var copy = (await imported.Content.ReadFromJsonAsync<PlaylistDto>())!;
        Assert.False(copy.IsAutomatic);
        Assert.Equal(new[] { second.Id, first.Id }, copy.Items.Select(item => item.GameId));
        Assert.True((await client.GetFromJsonAsync<PlaylistDto>($"/api/playlists/{source.Id}"))!.IsAutomatic);
    }

    [Fact]
    public async Task Automatic_list_add_validates_rules_before_changing_status_and_supports_exclusion()
    {
        var client = await CreateClientAsync("HouseholdUserA");
        var game = await CreateGameAsync(client, "Guided intake test");
        var statusResponse = await client.PostAsJsonAsync("/api/gamestatus", new { name = "Must intake test", isActive = true });
        statusResponse.EnsureSuccessStatusCode();
        var status = (await statusResponse.Content.ReadFromJsonAsync<GameStatusDto>())!;
        var create = await client.PostAsJsonAsync("/api/playlists", new PlaylistCreateDto
        {
            Name = "Guided automatic intake",
            IsAutomatic = true,
            Rules = new PlaylistRulesDto { StatusIds = [status.Id], MinGrade = 90 }
        });
        create.EnsureSuccessStatusCode();
        var playlist = (await create.Content.ReadFromJsonAsync<PlaylistDto>())!;
        var rejected = await client.PostAsJsonAsync($"/api/playlists/{playlist.Id}/items", new AddPlaylistItemDto { GameId = game.Id, StatusId = status.Id });
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        Assert.Equal(game.StatusId, (await GetGameAsync(client, game.Id)).StatusId);
        (await client.PutAsJsonAsync($"/api/games/{game.Id}", new { grade = 95 })).EnsureSuccessStatusCode();
        (await client.PostAsJsonAsync($"/api/playlists/{playlist.Id}/items", new AddPlaylistItemDto { GameId = game.Id, StatusId = status.Id })).EnsureSuccessStatusCode();
        Assert.Equal(status.Id, (await GetGameAsync(client, game.Id)).StatusId);
        var detail = (await client.GetFromJsonAsync<PlaylistDto>($"/api/playlists/{playlist.Id}"))!;
        Assert.Contains(detail.Items, item => item.GameId == game.Id);
        (await client.DeleteAsync($"/api/playlists/{playlist.Id}/items/{game.Id}")).EnsureSuccessStatusCode();
        Assert.DoesNotContain((await client.GetFromJsonAsync<PlaylistDto>($"/api/playlists/{playlist.Id}"))!.Items, item => item.GameId == game.Id);
        Assert.Equal(status.Id, (await GetGameAsync(client, game.Id)).StatusId);
        (await client.PostAsJsonAsync($"/api/playlists/{playlist.Id}/items", new AddPlaylistItemDto { GameId = game.Id })).EnsureSuccessStatusCode();
        Assert.Contains((await client.GetFromJsonAsync<PlaylistDto>($"/api/playlists/{playlist.Id}"))!.Items, item => item.GameId == game.Id);
    }

    [Fact]
    public async Task Automatic_list_says_why_a_game_stays_out_and_takes_it_by_hand_without_changing_it()
    {
        var client = await CreateClientAsync("HouseholdUserA");
        var game = await CreateGameAsync(client, "Handpicked saga: A Realm Beyond");
        var next = (await (await client.PostAsJsonAsync("/api/gamestatus", new { name = "Handpicked next", isActive = true })).Content.ReadFromJsonAsync<GameStatusDto>())!;
        var create = await client.PostAsJsonAsync("/api/playlists", new PlaylistCreateDto
        {
            Name = "Handpicked classics",
            IsAutomatic = true,
            Rules = new PlaylistRulesDto { Search = "Handpicked saga", ReleasedToYear = 2010, AnyOf = [new() { Search = "Handpicked saga", StatusIds = [next.Id] }] }
        });
        create.EnsureSuccessStatusCode();
        var playlist = (await create.Content.ReadFromJsonAsync<PlaylistDto>())!;
        Assert.Empty(playlist.Items);

        var fit = (await client.GetFromJsonAsync<PlaylistFitDto>($"/api/playlists/{playlist.Id}/fit/{game.Id}"))!;
        Assert.False(fit.Matches);
        Assert.Equal(["releasedToYear"], fit.Unmet[0]);
        Assert.Equal(["statusIds"], fit.Unmet[1]);
        // The status opens only the second set; the first one is about something else.
        Assert.Equal([next.Id], fit.StatusIds);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync($"/api/playlists/{playlist.Id}/items", new AddPlaylistItemDto { GameId = game.Id })).StatusCode);

        (await client.PostAsJsonAsync($"/api/playlists/{playlist.Id}/items", new AddPlaylistItemDto { GameId = game.Id, AlwaysInclude = true })).EnsureSuccessStatusCode();
        var detail = (await client.GetFromJsonAsync<PlaylistDto>($"/api/playlists/{playlist.Id}"))!;
        Assert.Equal(game.Id, Assert.Single(detail.Items).GameId);
        Assert.Equal(game.StatusId, (await GetGameAsync(client, game.Id)).StatusId);

        (await client.DeleteAsync($"/api/playlists/{playlist.Id}/items/{game.Id}")).EnsureSuccessStatusCode();
        detail = (await client.GetFromJsonAsync<PlaylistDto>($"/api/playlists/{playlist.Id}"))!;
        Assert.Empty(detail.Items);
        Assert.Empty(detail.Rules!.IncludedGameIds);
        Assert.True((await client.GetFromJsonAsync<PlaylistFitDto>($"/api/playlists/{playlist.Id}/fit/{game.Id}"))!.Excluded);
        (await client.PostAsJsonAsync($"/api/playlists/{playlist.Id}/items", new AddPlaylistItemDto { GameId = game.Id, AlwaysInclude = true })).EnsureSuccessStatusCode();
        Assert.Single((await client.GetFromJsonAsync<PlaylistDto>($"/api/playlists/{playlist.Id}"))!.Items);

        var other = await CreateClientAsync("HouseholdUserB");
        Assert.Equal(HttpStatusCode.NotFound, (await other.GetAsync($"/api/playlists/{playlist.Id}/fit/{game.Id}")).StatusCode);
    }

    [Fact]
    public async Task Automatic_list_groups_status_priorities_and_allows_free_override()
    {
        var client = await CreateClientAsync("HouseholdUserA");
        var must = await CreateGameAsync(client, "Priority must test");
        var goal = await CreateGameAsync(client, "Priority goal test");
        var response = await client.PostAsJsonAsync("/api/gamestatus", new { name = "Goal priority test", isActive = true });
        response.EnsureSuccessStatusCode();
        var status = (await response.Content.ReadFromJsonAsync<GameStatusDto>())!;
        (await client.PatchAsJsonAsync($"/api/games/{goal.Id}/status", new { statusId = status.Id })).EnsureSuccessStatusCode();
        var rules = new PlaylistRulesDto { Search = "Priority", StatusIds = [must.StatusId, status.Id], GroupByStatus = true, StatusPriorityIds = [must.StatusId, status.Id], OrderedGameIds = [goal.Id, must.Id] };
        var created = await client.PostAsJsonAsync("/api/playlists", new PlaylistCreateDto { Name = "Status priority test", IsAutomatic = true, Rules = rules });
        created.EnsureSuccessStatusCode();
        var playlist = (await created.Content.ReadFromJsonAsync<PlaylistDto>())!;
        Assert.Equal(must.Id, playlist.Items[0].GameId);
        (await client.PostAsJsonAsync($"/api/playlists/{playlist.Id}/items/reorder", new ReorderPlaylistItemsDto { OrderedIds = [goal.Id, must.Id] })).EnsureSuccessStatusCode();
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var context = scope.ServiceProvider.GetRequiredService<GamesDbContext>();
            Assert.False(await context.PlaylistItems.AnyAsync(item => item.PlaylistId == playlist.Id));
        }
        rules.GroupByStatus = false;
        (await client.PutAsJsonAsync($"/api/playlists/{playlist.Id}", new PlaylistUpdateDto { Rules = rules })).EnsureSuccessStatusCode();
        Assert.Equal(goal.Id, (await client.GetFromJsonAsync<PlaylistDto>($"/api/playlists/{playlist.Id}"))!.Items[0].GameId);
    }

    [Fact]
    public async Task Playlist_groups_are_private_and_deletion_preserves_playlists()
    {
        var owner = await CreateClientAsync("HouseholdUserA");
        var other = await CreateClientAsync("HouseholdUserB");
        var response = await owner.PostAsJsonAsync("/api/playlists/groups", new { name = "Sagas" });
        response.EnsureSuccessStatusCode();
        var group = (await response.Content.ReadFromJsonAsync<PlaylistGroupDto>())!;
        var secondResponse = await owner.PostAsJsonAsync("/api/playlists/groups", new { name = "Backlog group" });
        secondResponse.EnsureSuccessStatusCode();
        var secondGroup = (await secondResponse.Content.ReadFromJsonAsync<PlaylistGroupDto>())!;
        var groupIds = (await owner.GetFromJsonAsync<List<PlaylistGroupDto>>("/api/playlists/groups"))!.Select(item => item.Id).Reverse().ToList();
        (await owner.PostAsJsonAsync("/api/playlists/groups/reorder", new { orderedIds = groupIds })).EnsureSuccessStatusCode();
        Assert.Equal(groupIds, (await owner.GetFromJsonAsync<List<PlaylistGroupDto>>("/api/playlists/groups"))!.Select(item => item.Id).ToList());
        var withUngrouped = new List<int>(groupIds);
        withUngrouped.Insert(1, 0);
        (await owner.PostAsJsonAsync("/api/playlists/groups/reorder", new { orderedIds = withUngrouped })).EnsureSuccessStatusCode();
        var remembered = (await owner.GetFromJsonAsync<List<PlaylistGroupDto>>("/api/playlists/groups"))!;
        Assert.True(remembered[0].SortOrder < 0);
        Assert.True(remembered[1].SortOrder > 0);
        Assert.Equal(HttpStatusCode.BadRequest, (await other.PostAsJsonAsync("/api/playlists/groups/reorder", new { orderedIds = groupIds })).StatusCode);
        (await owner.DeleteAsync($"/api/playlists/groups/{secondGroup.Id}")).EnsureSuccessStatusCode();
        var playlist = await CreatePlaylistAsync(owner, "Grouped saga test");
        (await owner.PostAsJsonAsync($"/api/playlists/{playlist.Id}/move", new { groupId = group.Id })).EnsureSuccessStatusCode();
        Assert.Equal(group.Id, (await owner.GetFromJsonAsync<PlaylistDto>($"/api/playlists/{playlist.Id}"))!.GroupId);
        Assert.DoesNotContain((await other.GetFromJsonAsync<List<PlaylistGroupDto>>("/api/playlists/groups"))!, candidate => candidate.Id == group.Id);
        Assert.Equal(HttpStatusCode.NotFound, (await other.DeleteAsync($"/api/playlists/groups/{group.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await owner.PostAsJsonAsync("/api/playlists/groups", new { name = "sagas" })).StatusCode);
        (await owner.PutAsJsonAsync($"/api/playlists/groups/{group.Id}", new { name = "Series" })).EnsureSuccessStatusCode();
        (await owner.DeleteAsync($"/api/playlists/groups/{group.Id}")).EnsureSuccessStatusCode();
        Assert.Null((await owner.GetFromJsonAsync<PlaylistDto>($"/api/playlists/{playlist.Id}"))!.GroupId);
    }

    [Fact]
    public async Task An_owned_folder_color_survives_rename_and_can_be_cleared()
    {
        var owner = await CreateClientAsync("HouseholdUserA"); var other = await CreateClientAsync("HouseholdUserB");
        var created = await owner.PostAsJsonAsync("/api/playlists/groups", new { name = "Colors fixture", color = "#4575c4" }); created.EnsureSuccessStatusCode();
        var group = (await created.Content.ReadFromJsonAsync<PlaylistGroupDto>())!;
        Assert.Equal("#4575C4", group.Color);
        var route = $"/api/playlists/groups/{group.Id}";
        Assert.Equal(HttpStatusCode.NotFound, (await other.PutAsJsonAsync(route, new { name = "Foreign", color = "#FFFFFF" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await owner.PutAsJsonAsync(route, new { name = "Invalid", color = "red" })).StatusCode);
        var renamed = await owner.PutAsJsonAsync(route, new { name = "Renamed color fixture" }); renamed.EnsureSuccessStatusCode();
        Assert.Equal(group.Color, (await renamed.Content.ReadFromJsonAsync<PlaylistGroupDto>())!.Color);
        var cleared = await owner.PutAsJsonAsync(route, new { name = "Renamed color fixture", color = (string?)null }); cleared.EnsureSuccessStatusCode();
        Assert.Null((await cleared.Content.ReadFromJsonAsync<PlaylistGroupDto>())!.Color);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Duplicating_a_playlist_copies_its_folder_and_definition_once(bool automatic)
    {
        var owner = await CreateClientAsync("HouseholdUserA"); var other = await CreateClientAsync("HouseholdUserB");
        var existing = await CreateGameAsync(owner, $"Duplicate fixture game {automatic}");
        var second = await CreateGameAsync(owner, $"Duplicate fixture next {automatic}");
        var groupRequest = await owner.PostAsJsonAsync("/api/playlists/groups", new { name = $"Duplicate fixture folder {automatic}" }); groupRequest.EnsureSuccessStatusCode();
        var group = (await groupRequest.Content.ReadFromJsonAsync<PlaylistGroupDto>())!;
        var create = await owner.PostAsJsonAsync("/api/playlists", new PlaylistCreateDto
        {
            Name = $"Duplicate fixture original {automatic}",
            Description = "Keep the description",
            IsAutomatic = automatic,
            HeroUrl = "https://images.test/playlist.jpg",
            MaxLength = 3,
            Rules = new() { Search = $"fixture game {automatic}", OrderedGameIds = [existing.Id], ExcludedGameIds = [second.Id] }
        });
        create.EnsureSuccessStatusCode(); var source = (await create.Content.ReadFromJsonAsync<PlaylistDto>())!;
        (await owner.PostAsJsonAsync($"/api/playlists/{source.Id}/move", new { groupId = group.Id })).EnsureSuccessStatusCode();
        if (!automatic)
            foreach (var id in new[] { second.Id, existing.Id }) (await owner.PostAsJsonAsync($"/api/playlists/{source.Id}/items", new { gameId = id })).EnsureSuccessStatusCode();
        source = (await owner.GetFromJsonAsync<PlaylistDto>($"/api/playlists/{source.Id}"))!;
        var route = $"/api/playlists/{source.Id}/duplicate"; var name = $"Duplicate fixture new {automatic}";
        Assert.Equal(HttpStatusCode.NotFound, (await other.PostAsJsonAsync(route, new { name })).StatusCode);
        var copied = await owner.PostAsJsonAsync(route, new { name = $" {name} " }); Assert.Equal(HttpStatusCode.Created, copied.StatusCode);
        var copy = (await copied.Content.ReadFromJsonAsync<PlaylistDto>())!;
        Assert.NotEqual(source.Id, copy.Id); Assert.Equal(name, copy.Name); Assert.Equal(group.Id, copy.GroupId);
        Assert.Equal(source.Description, copy.Description); Assert.Equal(source.HeroUrlOverride, copy.HeroUrlOverride); Assert.Equal(3, copy.MaxLength);
        Assert.Equal(source.Items.Select(item => item.GameId), copy.Items.Select(item => item.GameId));
        Assert.Equal(automatic, copy.IsAutomatic);
        if (automatic)
        {
            Assert.Equal(source.Rules!.OrderedGameIds, copy.Rules!.OrderedGameIds); Assert.Equal(source.Rules.ExcludedGameIds, copy.Rules.ExcludedGameIds);
            await using var scope = factory.Services.CreateAsyncScope();
            Assert.False(await scope.ServiceProvider.GetRequiredService<GamesDbContext>().PlaylistItems.AnyAsync(item => item.PlaylistId == copy.Id));
        }
        else Assert.Empty(copy.Items.Select(item => item.Id).Intersect(source.Items.Select(item => item.Id)));
        Assert.Equal(HttpStatusCode.Conflict, (await owner.PostAsJsonAsync(route, new { name })).StatusCode);
        Assert.Equal(source.Name, (await owner.GetFromJsonAsync<PlaylistDto>($"/api/playlists/{source.Id}"))!.Name);
    }

    [Fact]
    public async Task Playlist_import_requires_IDs_for_ambiguous_titles_instead_of_throwing()
    {
        var client = await CreateClientAsync("HouseholdUserA");
        var first = await CreateGameAsync(client, "Ambiguous backup title"); var second = await CreateGameAsync(client, first.Name);
        var invalid = await client.PostAsJsonAsync("/api/playlists/import", new PlaylistTransferDto { Name = "Ambiguous name fixture", Games = [new() { Name = first.Name }] });
        Assert.Equal(HttpStatusCode.NotFound, invalid.StatusCode);
        var valid = await client.PostAsJsonAsync("/api/playlists/import", new PlaylistTransferDto { Name = "Explicit edition fixture", Games = [new() { GameId = second.Id, Name = second.Name }] });
        valid.EnsureSuccessStatusCode(); Assert.Equal(second.Id, Assert.Single((await valid.Content.ReadFromJsonAsync<PlaylistDto>())!.Items).GameId);
    }

    private async Task<HttpClient> CreateClientAsync(string username)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await factory.CreateWebTokenAsync(username));
        return client;
    }

    private static async Task<PlaylistDto> CreatePlaylistAsync(HttpClient client, string name)
    {
        var response = await client.PostAsJsonAsync("/api/playlists", new PlaylistCreateDto { Name = name });
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<PlaylistDto>())!;
    }

    private static async Task<GameDto> GetGameAsync(HttpClient client, int id) => (await client.GetFromJsonAsync<GameDto>($"/api/games/{id}"))!;

    private static async Task<GameDto> CreateGameAsync(HttpClient client, string name)
    {
        var source = await GetGameAsync(client, 1);
        var response = await client.PostAsJsonAsync("/api/games", new GameCreateDto { Name = name, StatusId = source.StatusId });
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<GameDto>())!;
    }
}
