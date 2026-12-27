using System.Text.Json;
using GamesDatabase.Api.Application.Interfaces;
using GamesDatabase.Api.Application.Services;
using GamesDatabase.Api.Contracts;
using GamesDatabase.Api.Domain.Entities;
using GamesDatabase.Api.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace GamesDatabase.Api.Tests;

public sealed class ViewPlaylistConversionTests(GamesDatabaseApiFactory factory) : IClassFixture<GamesDatabaseApiFactory>
{
    private static ViewFilter Filter(FilterField field, FilterOperator op, object? value = null, object? second = null) => new() { Field = field, Operator = op, Value = value, SecondValue = second };
    private static ViewFilter During(FilterField field, int year) => Filter(field, FilterOperator.Between, $"{year}-01-01", $"{year}-12-31");
    private static FilterGroup Any(params ViewFilter[] filters) => new() { CombineWith = FilterLogic.Or, Filters = [.. filters] };
    private static FilterGroup All(params ViewFilter[] filters) => new() { Filters = [.. filters] };
    private static FilterGroup Played(int year) => Any(During(FilterField.Started, year), During(FilterField.Finished, year), During(FilterField.ReplayStarted, year), During(FilterField.ReplayFinished, year));
    private static GameView View(string name, int userId, SortField? sort, params FilterGroup[] groups) => new()
    {
        Name = name,
        UserId = userId,
        FiltersJson = JsonSerializer.Serialize(new ViewConfiguration { FilterGroups = [.. groups], Sorting = sort is { } field ? [new() { Field = field, Direction = SortDirection.Descending, Order = 1 }, new() { Field = SortField.Name, Order = 2 }] : [] })
    };

    private static async Task<(int UserId, int[] Statuses)> LibraryAsync(GamesDbContext db)
    {
        var user = new User { Username = "Views-" + Guid.NewGuid().ToString("N") };
        db.Users.Add(user);
        await db.SaveChangesAsync();
        var statuses = Enumerable.Range(0, 3).Select(index => new GameStatus { Name = "S" + index, UserId = user.Id, SortOrder = index }).ToArray();
        db.GameStatuses.AddRange(statuses);
        var replayType = new GameReplayType { Name = "Replay", UserId = user.Id };
        db.GameReplayTypes.Add(replayType);
        await db.SaveChangesAsync();
        for (var index = 0; index < 36; index++)
            db.Games.Add(new()
            {
                Name = (index % 4 == 0 ? "Pokémon " : index % 4 == 1 ? "pokemon " : "Game ") + index.ToString("D2"),
                UserId = user.Id,
                StatusId = statuses[index % 3].Id,
                Favorite = index % 5 == 0,
                Grade = index % 3 == 0 ? null : 40 + index % 7 * 10,
                Critic = 50 + index,
                Story = index % 6 == 5 ? null : 1 + index,
                Started = index % 2 == 0 ? $"{2023 + index % 3}-05-01" : null,
                Finished = index % 4 == 0 ? $"{2024 + index % 2}-06-01" : null,
                Released = $"{2022 + index % 4}-03-01",
                GameReplays = index % 9 == 0 ? [new() { UserId = user.Id, ReplayTypeId = replayType.Id, Started = "2024-02-01", Grade = 95 }] : []
            });
        await db.SaveChangesAsync();
        return (user.Id, statuses.Select(status => status.Id).ToArray());
    }

    [Fact]
    public async Task Every_view_becomes_one_playlist_with_the_same_games_and_home_shows_it()
    {
        await factory.EnsureSeededAsync();
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<GamesDbContext>();
        var playlists = scope.ServiceProvider.GetRequiredService<IPlaylistService>();
        var (userId, statuses) = await LibraryAsync(db);
        var folder = new PlaylistGroup { UserId = userId, Name = "Years" };
        db.Add(folder);
        await db.SaveChangesAsync();
        var existing = new Playlist { UserId = userId, Name = "Games 2025", IsAutomatic = true, GroupId = folder.Id, SortOrder = 4, RulesJson = JsonSerializer.Serialize(new PlaylistRulesDto { PlayedYear = 2025, SortBy = "EffectivePlayedDate" }) };
        db.Playlists.AddRange(existing, new Playlist { UserId = userId, Name = "pokémon", SortOrder = 5 });
        GameView[] views =
        [
            View("2024", userId, SortField.EffectiveGrade, Played(2024)),
            View("2025", userId, SortField.EffectiveGrade, Played(2025)),
            View("GOTY 2024", userId, SortField.EffectiveGrade, Any(During(FilterField.Released, 2024), During(FilterField.ReplayReleased, 2024)),
                Any(Filter(FilterField.Started, FilterOperator.LessThanOrEqual, "2024-12-31"), During(FilterField.Finished, 2024), During(FilterField.ReplayStarted, 2024), During(FilterField.ReplayFinished, 2024))),
            View("Two states", userId, SortField.Status, Any(Filter(FilterField.StatusId, FilterOperator.Equals, statuses[0]), Filter(FilterField.StatusId, FilterOperator.Equals, statuses[2]))),
            View("Pokémon", userId, SortField.Released, Any(Filter(FilterField.Name, FilterOperator.Contains, "Pokemon"), Filter(FilterField.Name, FilterOperator.Contains, "Pokémon"))),
            View("Graded", userId, SortField.Grade, All(Filter(FilterField.Grade, FilterOperator.GreaterThan, 60))),
            View("Ungraded", userId, null, All(Filter(FilterField.Grade, FilterOperator.IsNull))),
            View("Short", userId, SortField.Story, All(Filter(FilterField.Story, FilterOperator.LessThanOrEqual, 10))),
            View("Favorites", userId, SortField.Favorite, All(Filter(FilterField.Favorite, FilterOperator.Equals, true))),
            View("Either and both", userId, SortField.Critic, Any(Filter(FilterField.Favorite, FilterOperator.Equals, true), Filter(FilterField.Critic, FilterOperator.GreaterThanOrEqual, 80)), All(Filter(FilterField.StatusId, FilterOperator.Equals, statuses[0])))
        ];
        views[4].PinnedSlot = 1;
        views[4].LastUsedAt = new DateTime(2026, 12, 7, 0, 0, 0, DateTimeKind.Utc);
        var impossible = View("Comment", userId, null, All(Filter(FilterField.Comment, FilterOperator.Contains, "x")));
        db.GameViews.AddRange([.. views, impossible]);
        await db.SaveChangesAsync();
        db.CollectionPreferences.Add(new()
        {
            UserId = userId,
            HomeConfigJson = JsonSerializer.Serialize(new HomeConfigDto { Rows = [new() { Id = "a", Title = "Mine", Source = new() { Kind = "view", ViewId = views[1].Id } }, new() { Id = "b", Source = new() { Kind = "view", ViewId = impossible.Id } }] }, new JsonSerializerOptions(JsonSerializerDefaults.Web))
        });
        await db.SaveChangesAsync();
        var filter = new ViewFilterService();
        var expected = views.ToDictionary(view => view.Name, view => filter.ApplyFilters(db.Games, JsonSerializer.Deserialize<ViewConfiguration>(view.FiltersJson)!, userId).Select(game => game.Id).ToHashSet());

        Assert.True(await ViewPlaylistConversion.RunAsync(db) >= views.Length);

        var lists = (await playlists.GetPlaylistsAsync(userId)).ToList();
        Assert.Equal(views.Length + 1, lists.Count); // 2025 already existed; the other pokémon list keeps its name.
        foreach (var view in views)
        {
            var name = view.Name switch { "2025" => "Games 2025", "Pokémon" => "Pokémon (2)", _ => view.Name };
            var list = (await playlists.GetPlaylistByIdAsync(lists.Single(item => item.Name == name).Id, userId))!;
            Assert.NotEmpty(list.Items);
            Assert.True(expected[view.Name].SetEquals(list.Items.Select(item => item.GameId)), view.Name);
        }
        Assert.Equal(folder.Id, lists.Single(list => list.Name == "2024").GroupId);
        Assert.Single(lists.Single(list => list.Name == "Either and both").Rules!.AnyOf);
        Assert.Equal("Grade", (lists.Single(list => list.Name == "Graded").Rules!).SortBy);
        var pinned = Assert.Single(lists, list => list.Pinned);
        Assert.Equal("Pokémon (2)", pinned.Name);
        Assert.Equal(views[4].LastUsedAt, pinned.LastOpenedAt);

        var home = (await scope.ServiceProvider.GetRequiredService<ICollectionService>().GetHomeAsync(userId)).Rows;
        Assert.Equal(("playlist", (int?)existing.Id, "Mine"), (home[0].Source.Kind, home[0].Source.PlaylistId, home[0].Title));
        Assert.Equal(("view", (int?)impossible.Id), (home[1].Source.Kind, home[1].Source.ViewId));

        // The views stay, and a playlist that is deleted afterwards does not come back.
        Assert.Equal(views.Length + 1, await db.GameViews.CountAsync(view => view.UserId == userId));
        Assert.True((await playlists.DeletePlaylistAsync(lists.Single(list => list.Name == "Short").Id, userId)).Success);
        Assert.Equal(0, await ViewPlaylistConversion.RunAsync(db));
        Assert.Equal(views.Length, (await playlists.GetPlaylistsAsync(userId)).Count());
    }

    [Fact]
    public async Task Alternatives_add_games_and_an_empty_one_is_rejected()
    {
        await factory.EnsureSeededAsync();
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<GamesDbContext>();
        var playlists = scope.ServiceProvider.GetRequiredService<IPlaylistService>();
        var (userId, statuses) = await LibraryAsync(db);
        var games = await db.Games.AsNoTracking().Include(game => game.GameReplays).Where(game => game.UserId == userId).ToListAsync();
        async Task Expect(PlaylistRulesDto rules, Func<Game, bool> match)
        {
            var page = await playlists.GetRulesPageAsync(rules, null, userId, 1, 200, null);
            Assert.True(page.Success, page.Error);
            var ids = games.Where(match).Select(game => game.Id).ToHashSet();
            Assert.NotEmpty(ids);
            Assert.True(ids.Count < games.Count);
            Assert.True(ids.SetEquals(page.Data!.Data.Select(game => game.Id)));
            Assert.Equal(ids.Count, page.Data.TotalCount);
            Assert.Equal(ids.Count, (await playlists.PreviewAsync(new() { Rules = rules }, userId)).Data!.TotalMatches);
        }
        var excluded = games.First(game => game.Favorite).Id;
        await Expect(new() { Favorite = true, AnyOf = [new() { StatusIds = [statuses[1]], MinCritic = 70 }, new() { GotyYear = 2024 }], ExcludedGameIds = [excluded], SortBy = "Added" },
            game => game.Id != excluded && (game.Favorite || game.StatusId == statuses[1] && game.Critic >= 70 || game.Released!.StartsWith("2024") && (string.CompareOrdinal(game.Started, "2024-12-31") <= 0 && game.Started != null || game.Finished?.StartsWith("2024") == true || game.GameReplays.Count > 0)));
        await Expect(new() { ExcludedStatusIds = [statuses[0]], HasGrade = true, SortBy = "Playtime" }, game => game.StatusId != statuses[0] && game.Grade != null);
        await Expect(new() { MinStory = 5, MaxStory = 12, SortBy = "Completion" }, game => game.Story is >= 5 and <= 12);
        await Expect(new() { StartedFrom = "2024-02-01", StartedTo = "2024-05-01", SortBy = "EffectiveGrade", SortDescending = true }, game => game.Started == "2024-05-01" || game.GameReplays.Count > 0);
        await Expect(new() { FinishedTo = "2024-12-31", SortBy = "EffectivePlayedDate" }, game => game.Finished == "2024-06-01");
        await Expect(new() { HasReplays = true }, game => game.GameReplays.Count > 0);

        Assert.NotNull(PlaylistService.ValidateRules(new() { Favorite = true, AnyOf = [new()] }));
        Assert.NotNull(PlaylistService.ValidateRules(new() { AnyOf = [new() { Favorite = true }] }));
        Assert.NotNull(PlaylistService.ValidateRules(new() { Favorite = true, AnyOf = [new() { MinGrade = 101 }] }));
        Assert.NotNull(PlaylistService.ValidateRules(new() { StartedFrom = "2024-02-31" }));
        Assert.NotNull(PlaylistService.ValidateRules(new() { AddedFrom = "2024-03-01", AddedTo = "2024-02-01" }));
        Assert.Null(PlaylistService.ValidateRules(new()));
    }

    [Fact]
    public async Task Pinning_and_opening_belong_to_the_owner_and_are_not_a_change_of_the_list()
    {
        await factory.EnsureSeededAsync();
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<GamesDbContext>();
        var playlists = scope.ServiceProvider.GetRequiredService<IPlaylistService>();
        var (userId, _) = await LibraryAsync(db);
        var (stranger, _) = await LibraryAsync(db);
        var list = (await playlists.CreatePlaylistAsync(new() { Name = "Mine" }, userId)).Data!;
        Assert.True((await playlists.SetPinnedAsync(list.Id, true, stranger)).NotFound);
        Assert.True((await playlists.RecordOpenedAsync(list.Id, stranger)).NotFound);
        Assert.True((await playlists.SetPinnedAsync(list.Id, true, userId)).Success);
        Assert.True((await playlists.RecordOpenedAsync(list.Id, userId)).Success);
        var stored = Assert.Single(await playlists.GetPlaylistsAsync(userId));
        Assert.True(stored.Pinned);
        Assert.NotNull(stored.LastOpenedAt);
        Assert.Equal(list.UpdatedAt, stored.UpdatedAt);
    }
}
