using System.Text.Json;
using GamesDatabase.Api.Application.Interfaces;
using GamesDatabase.Api.Application.Services;
using GamesDatabase.Api.Common;
using GamesDatabase.Api.Contracts;
using GamesDatabase.Api.Domain.Entities;
using GamesDatabase.Api.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace GamesDatabase.Api.Tests;

public sealed class ReleaseCalendarTests
{
    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("2026", false)]
    [InlineData("2026-02-31", false)]
    [InlineData("2026-11-40", false)]
    [InlineData("2026-12-01garbage", false)]
    [InlineData("2026-11-25", false)]
    [InlineData("2026-11-26", true)]
    [InlineData("2026-11-26T23:59:59-11:00", true)]
    [InlineData("2027-01-01", true)]
    [InlineData("2199-12-31", true)]
    public void Upcoming_requires_a_real_date_and_includes_today_without_an_upper_horizon(string? released, bool expected) =>
        Assert.Equal(expected, ReleaseDateMatching.OnOrAfter(released, "2026-11-26"));

    [Fact]
    public void Today_uses_the_rules_timezone_instead_of_utc_or_the_server_timezone()
    {
        var now = DateTimeOffset.Parse("2026-11-25T10:30:00Z");
        Assert.Equal("2026-11-26", ReleaseDateMatching.Today(ReleaseDateMatching.FindTimeZone("Pacific/Kiritimati")!, now));
        Assert.Equal("2026-11-24", ReleaseDateMatching.Today(ReleaseDateMatching.FindTimeZone("Pacific/Pago_Pago")!, now));
        Assert.Equal("2026-11-25", ReleaseDateMatching.Today(TimeZoneInfo.Utc, now));
    }

    [Theory]
    [InlineData(null, 2025, false)]
    [InlineData("", 2025, false)]
    [InlineData("2025", 2025, false)]
    [InlineData("2025-02-31", 2025, false)]
    [InlineData("2025-13-01", 2025, false)]
    [InlineData("2025-12-31garbage", 2025, false)]
    [InlineData("2025-01-01", 2025, true)]
    [InlineData("2025-12-31", 2025, true)]
    [InlineData("2025-12-31T23:59:59-11:00", 2025, true)]
    [InlineData("2024-12-31", 2025, false)]
    [InlineData("2026-01-01", 2025, false)]
    public void Release_year_requires_a_real_stored_calendar_date(string? released, int year, bool expected) =>
        Assert.Equal(expected, ReleaseDateMatching.InYear(released, year));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("Not/A_Timezone")]
    public void Upcoming_validation_never_silently_substitutes_a_timezone(string? zone)
    {
        Assert.NotNull(PlaylistService.ValidateRules(new() { UpcomingReleases = true, ReleaseTimeZone = zone }));
        Assert.Null(PlaylistService.ValidateRules(new() { UpcomingReleases = false, ReleaseTimeZone = zone }));
    }
}

public sealed class PlaylistTemplateRulesTests(GamesDatabaseApiFactory factory) : IClassFixture<GamesDatabaseApiFactory>
{
    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public async Task Release_rule_is_shared_by_preview_playlist_home_and_full_results_and_rolls_forward()
    {
        await factory.EnsureSeededAsync();
        await using var scope = factory.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<GamesDbContext>();
        var owner = await context.Games.SingleAsync(game => game.Id == factory.UserAGameId);
        var other = await context.Games.SingleAsync(game => game.Id == factory.UserBGameId);
        var prefix = "Release template " + Guid.NewGuid().ToString("N");
        Game New(string label, string? released, bool foreign = false) => new() { Name = prefix + label, UserId = foreign ? other.UserId : owner.UserId, StatusId = foreign ? other.StatusId : owner.StatusId, Released = released };
        var today = New(" today", "2026-11-26");
        var later = New(" later", "2027-01-01");
        var far = New(" far", "2199-12-31");
        context.Games.AddRange(today, later, far,
            New(" timestamp", "2026-11-26T00:00:00-11:00"), New(" past", "2026-11-25"), New(" missing", null),
            New(" partial", "2026"), New(" invalid", "2026-11-40"), New(" garbage", "2026-12-01garbage"), New(" foreign", "2027-01-01", true));
        await context.SaveChangesAsync();
        var clock = new Clock(DateTimeOffset.Parse("2026-11-25T10:30:00Z"));
        var games = scope.ServiceProvider.GetRequiredService<IGameService>();
        var service = new PlaylistService(context, games, new ViewFilterService(), clock);
        var rules = new PlaylistRulesDto { Search = prefix, UpcomingReleases = true, ReleaseTimeZone = "Pacific/Kiritimati", SortBy = "Released" };
        var preview = await service.PreviewAsync(new() { Rules = rules, PreviewCount = 1 }, owner.UserId);
        Assert.True(preview.Success);
        Assert.Equal(4, preview.Data!.TotalMatches);
        Assert.Equal(4, preview.Data.ReturnedCount);
        Assert.Equal(today.Id, Assert.Single(preview.Data.Games).Id);
        var page = await service.GetRulesPageAsync(rules, null, owner.UserId, 1, 200, null);
        Assert.Equal(4, page.Data!.TotalCount);
        Assert.Contains(page.Data.Data, game => game.Id == far.Id);

        var created = await service.CreatePlaylistAsync(new() { Name = prefix, IsAutomatic = true, Rules = rules }, owner.UserId);
        Assert.True(created.Success);
        var playlistId = created.Data!.Id;
        var storedRules = (await context.Playlists.AsNoTracking().SingleAsync(value => value.Id == playlistId)).RulesJson;
        Assert.Equal(4, (await service.GetPlaylistByIdAsync(playlistId, owner.UserId))!.Items.Count);
        Assert.Null(await service.GetPlaylistByIdAsync(playlistId, other.UserId));

        var home = new CollectionService(context, games, service);
        var row = new HomeRowDto { Id = "upcoming-template", Source = new() { Kind = "filter", Rules = rules }, PreviewCount = 1 };
        var config = await home.GetHomeAsync(owner.UserId);
        config.Rows = [row];
        Assert.True((await home.SaveHomeAsync(config, owner.UserId)).Success);
        var resolved = await home.ResolveHomeAsync(new() { Rows = [row] }, owner.UserId);
        Assert.Equal(4, Assert.Single(resolved.Data!).TotalMatches);
        Assert.Single(Assert.Single(resolved.Data!).Items);
        Assert.Equal(4, (await home.GetHomeRowGamesAsync(row.Id, owner.UserId, 1, 200, null))!.TotalCount);

        clock.Now = clock.Now.AddDays(1);
        var tomorrow = await service.GetPlaylistByIdAsync(playlistId, owner.UserId);
        Assert.Equal(new[] { later.Id, far.Id }, tomorrow!.Items.Select(item => item.GameId));
        Assert.Equal(storedRules, (await context.Playlists.AsNoTracking().SingleAsync(value => value.Id == playlistId)).RulesJson);
        Assert.False(await context.PlaylistItems.AnyAsync(item => item.PlaylistId == playlistId));
    }

    [Fact]
    public async Task Goty_uses_view_eligibility_and_replay_grade_in_preview_saved_playlist_and_export()
    {
        await factory.EnsureSeededAsync();
        await using var scope = factory.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<GamesDbContext>();
        var owner = await context.Games.SingleAsync(game => game.Id == factory.UserAGameId);
        var prefix = "GOTY template " + Guid.NewGuid().ToString("N");
        Game New(string label, string released, string? started, int grade) => new()
        {
            UserId = owner.UserId,
            StatusId = owner.StatusId,
            Name = $"{prefix} {label}",
            Released = released,
            Started = started,
            Grade = grade
        };
        var replay = New("replay", "2020-05-01", "2020-06-01", 50);
        var alpha = New("alpha", "2025-01-01", "2025-12-31", 90);
        var beta = New("beta", "2025-12-31", null, 90);
        beta.Finished = "2025-12-31";
        var notPlayed = New("not played", "2025-01-01", null, 100);
        var oldRelease = New("old release", "2023-01-01", "2025-06-01", 100);
        var type = new GameReplayType { UserId = owner.UserId, Name = prefix };
        context.Games.AddRange(replay, beta, alpha, notPlayed, oldRelease);
        context.GameReplayTypes.Add(type);
        await context.SaveChangesAsync();
        context.GameReplays.AddRange(
            new() { UserId = owner.UserId, GameId = replay.Id, ReplayTypeId = type.Id, Released = "2025-04-01", Started = "2025-04-02", Grade = 95 },
            new() { UserId = owner.UserId, GameId = alpha.Id, ReplayTypeId = type.Id, Released = "2026-04-01", Started = "2026-04-02", Grade = 100 });
        await context.SaveChangesAsync();

        var service = scope.ServiceProvider.GetRequiredService<IPlaylistService>();
        var rules = new PlaylistRulesDto { GotyYear = 2025, SortBy = "EffectiveGrade", SortDescending = true, Search = prefix };
        var expected = new[] { replay.Id, alpha.Id, beta.Id };
        var preview = await service.PreviewAsync(new() { Rules = rules }, owner.UserId);
        Assert.Equal(expected, preview.Data!.Games.Select(game => game.Id));
        var created = await service.CreatePlaylistAsync(new() { Name = prefix, IsAutomatic = true, Rules = rules }, owner.UserId);
        Assert.Equal(expected, created.Data!.Items.Select(item => item.GameId));
        var export = await service.ExportPlaylistAsync(created.Data.Id, PlaylistExportReference.Id, owner.UserId);
        Assert.Equal(expected.Select(id => (int?)id), export.Data!.Games.Select(game => game.GameId));

        notPlayed.Started = "2025-05-01";
        await context.SaveChangesAsync();
        var updated = await service.GetPlaylistByIdAsync(created.Data.Id, owner.UserId);
        Assert.Equal(new[] { notPlayed.Id, replay.Id, alpha.Id, beta.Id }, updated!.Items.Select(item => item.GameId));
    }

    [Fact]
    public async Task Played_year_includes_starts_finishes_and_replays_regardless_of_release_date()
    {
        await factory.EnsureSeededAsync();
        await using var scope = factory.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<GamesDbContext>();
        var owner = await context.Games.SingleAsync(game => game.Id == factory.UserAGameId);
        var prefix = "Played year " + Guid.NewGuid().ToString("N");
        Game New(string label, string? started, string? finished, int? grade) => new()
        {
            UserId = owner.UserId,
            StatusId = owner.StatusId,
            Name = $"{prefix} {label}",
            Released = "2001-01-01",
            Started = started,
            Finished = finished,
            Grade = grade
        };
        var start = New("started", "2025-01-01", null, null);
        var finish = New("finished", "2024-12-01", "2025-04-04", 95);
        var replay = New("replay", "2024-01-01", "2024-02-01", 50);
        var outside = New("outside", "2024-01-01", "2024-02-01", 100);
        outside.Released = "2025-01-01";
        var type = new GameReplayType { UserId = owner.UserId, Name = prefix };
        context.Games.AddRange(start, finish, replay, outside);
        context.GameReplayTypes.Add(type);
        await context.SaveChangesAsync();
        context.GameReplays.Add(new()
        {
            UserId = owner.UserId,
            GameId = replay.Id,
            ReplayTypeId = type.Id,
            Started = "2025-11-01",
            Finished = "2025-12-31",
            Grade = 85
        });
        await context.SaveChangesAsync();

        var service = scope.ServiceProvider.GetRequiredService<IPlaylistService>();
        var rules = new PlaylistRulesDto { PlayedYear = 2025, SortBy = "EffectivePlayedDate", SortDescending = true, Search = prefix };
        var created = await service.CreatePlaylistAsync(new() { Name = prefix, IsAutomatic = true, Rules = rules }, owner.UserId);
        Assert.Equal(new[] { replay.Id, finish.Id, start.Id }, created.Data!.Items.Select(item => item.GameId));

        rules.SortBy = "EffectiveGrade";
        var preview = await service.PreviewAsync(new() { Rules = rules }, owner.UserId);
        Assert.Equal(new[] { finish.Id, replay.Id, start.Id }, preview.Data!.Games.Select(game => game.Id));

        rules.PlayedYear = 2024;
        var otherYear = await service.PreviewAsync(new() { Rules = rules }, owner.UserId);
        Assert.Equal(new[] { outside.Id, finish.Id, replay.Id }, otherYear.Data!.Games.Select(game => game.Id));
    }

    [Fact]
    public async Task Release_year_ranks_by_the_selected_source_and_keeps_unscored_and_duplicate_id_rows_safe()
    {
        await factory.EnsureSeededAsync();
        await using var scope = factory.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<GamesDbContext>();
        var owner = await context.Games.SingleAsync(game => game.Id == factory.UserAGameId);
        var other = await context.Games.SingleAsync(game => game.Id == factory.UserBGameId);
        var prefix = "Release year template " + Guid.NewGuid().ToString("N");
        Game New(string label, string? released, int? critic, string? provider, bool foreign = false) => new()
        {
            UserId = foreign ? other.UserId : owner.UserId,
            StatusId = foreign ? other.StatusId : owner.StatusId,
            Name = $"{prefix} {label}",
            Released = released,
            Critic = critic,
            CriticProvider = provider
        };
        var a = New("a metacritic high", "2025-03-01", 92, "Metacritic");
        var b = New("b legacy metacritic", "2025-07-01", 88, null);
        var c = New("c blank provider", "2025-12-31T23:59:59-11:00", 85, "");
        var d = New("d metacritic low", "2025-01-01", 80, "Metacritic");
        var e = New("e steam high", "2025-02-01", 96, "SteamDB");
        var f = New("f steam low", "2025-04-01", 60, "SteamDB");
        var g = New("g opencritic", "2025-05-01", 99, "OpenCritic");
        var h = New("h no score", "2025-06-01", null, "Metacritic");
        var i = New("i no score no provider", "2025-08-01", null, null);
        var duplicateLow = New("o duplicate", "2025-09-01", 70, "Metacritic");
        var duplicateHigh = New("o duplicate", "2025-09-02", 71, "Metacritic");
        context.Games.AddRange(a, b, c, d, e, f, g, h, i, duplicateLow, duplicateHigh,
            New("j unknown date", null, 99, "Metacritic"),
            New("k invalid date", "2025-02-31", 99, "Metacritic"),
            New("l garbage date", "2025-03-01garbage", 99, "Metacritic"),
            New("m partial date", "2025", 99, "Metacritic"),
            New("n other year", "2024-12-31", 99, "Metacritic"),
            New("p foreign year", "2025-03-01", 99, "Metacritic", true));
        await context.SaveChangesAsync();

        var service = scope.ServiceProvider.GetRequiredService<IPlaylistService>();
        var rules = new PlaylistRulesDto { ReleaseYear = 2025, SortBy = "Metacritic", SortDescending = true, Search = prefix };
        var expectedMetacritic = new[] { a.Id, b.Id, c.Id, d.Id, duplicateHigh.Id, duplicateLow.Id, e.Id, f.Id, g.Id, h.Id, i.Id };
        var expectedSteam = new[] { e.Id, f.Id, a.Id, b.Id, c.Id, d.Id, g.Id, h.Id, i.Id, duplicateLow.Id, duplicateHigh.Id };

        var preview = await service.PreviewAsync(new() { Rules = rules, PreviewCount = 24 }, owner.UserId);
        Assert.True(preview.Success);
        Assert.Equal(expectedMetacritic, preview.Data!.Games.Select(game => game.Id));
        Assert.Equal(expectedMetacritic.Length, preview.Data.TotalMatches);

        var page = await service.GetRulesPageAsync(rules, null, owner.UserId, 1, 200, null);
        Assert.Equal(expectedMetacritic, page.Data!.Data.Select(game => game.Id));

        var created = await service.CreatePlaylistAsync(new() { Name = prefix, IsAutomatic = true, Rules = rules }, owner.UserId);
        Assert.True(created.Success);
        Assert.Equal(expectedMetacritic, created.Data!.Items.Select(item => item.GameId));
        Assert.Equal(created.Data.Items.Count, created.Data.Items.Select(item => item.GameId).Distinct().Count());
        Assert.False(await context.PlaylistItems.AnyAsync(item => item.PlaylistId == created.Data.Id));

        rules.SortBy = "Steam";
        var steam = await service.PreviewAsync(new() { Rules = rules, PreviewCount = 24 }, owner.UserId);
        Assert.Equal(expectedSteam, steam.Data!.Games.Select(game => game.Id));

        Assert.NotNull(PlaylistService.ValidateRules(new() { ReleaseYear = 1899 }));
        Assert.NotNull(PlaylistService.ValidateRules(new() { ReleaseYear = 2101 }));
        Assert.NotNull(PlaylistService.ValidateRules(new() { GotyYear = 2025, ReleaseYear = 2025 }));
        Assert.NotNull(PlaylistService.ValidateRules(new() { PlayedYear = 2025, ReleaseYear = 2025 }));
        Assert.Null(PlaylistService.ValidateRules(new() { ReleaseYear = 2025, SortBy = "Metacritic", SortDescending = true }));
    }

    [Fact]
    public async Task Playing_rule_follows_the_semantic_role_not_its_name_or_focus_and_does_not_expand_when_missing()
    {
        await factory.EnsureSeededAsync();
        await using var scope = factory.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<GamesDbContext>();
        var owner = await context.Games.SingleAsync(game => game.Id == factory.UserAGameId);
        var prefix = "Playing template " + Guid.NewGuid().ToString("N");
        var real = new GameStatus { UserId = owner.UserId, Name = "En cours", StatusType = SpecialStatusType.Playing, IsActive = true };
        var fake = new GameStatus { UserId = owner.UserId, Name = "Playing", IsActive = true };
        context.GameStatuses.AddRange(real, fake);
        await context.SaveChangesAsync();
        var playing = new Game { UserId = owner.UserId, StatusId = real.Id, Name = prefix + " actual", Grade = 95 };
        var notPlaying = new Game { UserId = owner.UserId, StatusId = fake.Id, Name = prefix + " not playing", Grade = 85 };
        context.Games.AddRange(playing, notPlaying);
        await context.SaveChangesAsync();
        var games = scope.ServiceProvider.GetRequiredService<IGameService>();
        var service = new PlaylistService(context, games, new ViewFilterService());
        var rules = new PlaylistRulesDto { Search = prefix, PlayingNow = true, MinGrade = 90, SortBy = "Name" };
        var created = await service.CreatePlaylistAsync(new() { Name = prefix, IsAutomatic = true, Rules = rules }, owner.UserId);
        Assert.Equal(playing.Id, Assert.Single(created.Data!.Items).GameId);
        var rejected = await service.AddItemAsync(created.Data.Id, new() { GameId = notPlaying.Id, StatusId = real.Id }, owner.UserId);
        Assert.False(rejected.Success);
        Assert.Equal(fake.Id, (await context.Games.AsNoTracking().SingleAsync(game => game.Id == notPlaying.Id)).StatusId);
        notPlaying.Grade = 95;
        await context.SaveChangesAsync();
        Assert.True((await service.AddItemAsync(created.Data.Id, new() { GameId = notPlaying.Id, StatusId = real.Id }, owner.UserId)).Success);

        real.StatusType = SpecialStatusType.None;
        await context.SaveChangesAsync();
        Assert.Empty((await service.GetPlaylistByIdAsync(created.Data.Id, owner.UserId))!.Items);
        fake.StatusType = SpecialStatusType.Playing;
        var reassigned = new Game { UserId = owner.UserId, StatusId = fake.Id, Name = prefix + " reassigned", Grade = 95 };
        context.Games.Add(reassigned);
        await context.SaveChangesAsync();
        Assert.Equal(reassigned.Id, Assert.Single((await service.GetPlaylistByIdAsync(created.Data.Id, owner.UserId))!.Items).GameId);
        Assert.True(JsonSerializer.Deserialize<PlaylistRulesDto>((await context.Playlists.AsNoTracking().SingleAsync(value => value.Id == created.Data.Id)).RulesJson!)!.PlayingNow);
    }
}
