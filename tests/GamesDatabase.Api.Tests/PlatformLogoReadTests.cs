using System.Data.Common;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using GamesDatabase.Api.Common;
using GamesDatabase.Api.Contracts;
using GamesDatabase.Api.Domain.Entities;
using GamesDatabase.Api.Infrastructure.Persistence;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace GamesDatabase.Api.Tests;

/// <summary>A platform logo can be hundreds of KB: whole-library reads must not fetch it once per game.</summary>
public sealed class PlatformLogoReadTests(GamesDatabaseApiFactory factory) : IClassFixture<GamesDatabaseApiFactory>
{
    private const int GameCount = 40;
    private const int LogoLength = 400_000;
    private const string UrlLogo = "https://logo.example.invalid/platform.png";

    [Fact]
    public async Task Whole_library_reads_do_not_repeat_the_stored_platform_logo_for_every_game()
    {
        var probe = new TextProbe();
        using var host = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.AddDbContext<GamesDbContext>(options => options.AddInterceptors(probe))));
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await factory.CreateWebTokenAsync("HouseholdUserA"));

        int dataPlatform, manual, automatic, view;
        await using (var scope = host.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<GamesDbContext>();
            var seed = await db.Games.SingleAsync(game => game.Id == factory.UserAGameId);
            var status = new GameStatus { UserId = seed.UserId, Name = "Playing logos", StatusType = SpecialStatusType.Playing };
            var withData = new GamePlatform { UserId = seed.UserId, Name = "Data logo", Logo = "DATA:image/png;base64," + new string('A', LogoLength) };
            var withUrl = new GamePlatform { UserId = seed.UserId, Name = "Url logo", Logo = UrlLogo };
            var games = Enumerable.Range(1, GameCount).Select(index => new Game
            {
                UserId = seed.UserId,
                Status = status,
                Name = $"Logo fixture {index:00}",
                Grade = index,
                Finished = "2024-05-01",
                Platform = index % 4 == 0 ? withUrl : withData,
                Developer = "Logo studio"
            }).ToList();
            var list = new Playlist { UserId = seed.UserId, Name = "Manual logos" };
            list.Items = games.Select((game, position) => new PlaylistItem { Game = game, Position = position }).ToList();
            var rules = new Playlist { UserId = seed.UserId, Name = "Automatic logos", IsAutomatic = true, RulesJson = "{}" };
            var saved = new GameView { UserId = seed.UserId, Name = "Logo view", FiltersJson = "{}" };
            db.AddRange(list, rules, saved);
            await db.SaveChangesAsync();
            (dataPlatform, manual, automatic, view) = (withData.Id, list.Id, rules.Id, saved.Id);
        }
        var logoRoute = $"/api/gameplatforms/{dataPlatform}/logo";

        async Task<T> Read<T>(Func<Task<HttpResponseMessage>> send)
        {
            probe.Characters = 0;
            probe.Armed = true;
            var response = await send();
            probe.Armed = false;
            response.EnsureSuccessStatusCode();
            // Far below one copy per game; the logo may be read once per platform to classify it.
            Assert.InRange(probe.Characters, 1, 3L * LogoLength);
            return (await response.Content.ReadFromJsonAsync<T>())!;
        }
        void AssertLogos(IEnumerable<GameDto> games)
        {
            var logos = games.Where(game => game.Developer == "Logo studio").ToList();
            Assert.NotEmpty(logos);
            Assert.All(logos, game =>
            {
                Assert.Equal(game.PlatformName == "Url logo" ? UrlLogo : logoRoute, game.PlatformLogo);
                Assert.Contains(game.PlatformName, new[] { "Data logo", "Url logo" });
            });
        }

        AssertLogos((await Read<PagedResult<GameDto>>(() => client.GetAsync("/api/games?pageSize=200"))).Data);
        var byPlatform = await Read<PagedResult<GameDto>>(() => client.GetAsync("/api/games?pageSize=200&sortBy=platform"));
        AssertLogos(byPlatform.Data);
        Assert.Equal(byPlatform.Data.Select(game => game.PlatformName).Order(StringComparer.OrdinalIgnoreCase), byPlatform.Data.Select(game => game.PlatformName));
        AssertLogos((await Read<PagedResult<GameDto>>(() => client.GetAsync($"/api/games?pageSize=200&viewId={view}"))).Data);

        var statistics = await Read<CollectionStatisticsDto>(() => client.GetAsync("/api/collection/statistics?year=2024&allRanking=true"));
        Assert.Equal(GameCount, statistics.Ranking.Count(record => record.Game.Developer == "Logo studio"));
        AssertLogos(statistics.Ranking.Select(record => record.Game));
        AssertLogos((await Read<PagedResult<GameDto>>(() => client.GetAsync("/api/collection/games?metric=all&pageSize=200"))).Data);
        AssertLogos((await Read<PlaylistDto>(() => client.GetAsync($"/api/playlists/{manual}"))).Items.Select(item => item.Game));
        AssertLogos((await Read<PlaylistDto>(() => client.GetAsync($"/api/playlists/{automatic}"))).Items.Select(item => item.Game));
        var rows = await Read<List<HomeRowResultDto>>(() => client.PostAsJsonAsync("/api/home/rows/resolve", new HomeResolveRequest
        {
            Rows =
            [
                new() { Id = "playing", Source = new() { Kind = "playingNow" }, PreviewCount = 24 },
                new() { Id = "manual", Source = new() { Kind = "playlist", PlaylistId = manual }, PreviewCount = 24 },
                new() { Id = "automatic", Source = new() { Kind = "playlist", PlaylistId = automatic }, PreviewCount = 24 },
                new() { Id = "filter", Source = new() { Kind = "filter", Rules = new() }, PreviewCount = 24 }
            ]
        }));
        Assert.All(rows, row => AssertLogos(row.Items));
    }

    /// <summary>Repeats each read of the request and counts the text SQLite hands to the API.</summary>
    private sealed class TextProbe : DbCommandInterceptor
    {
        public volatile bool Armed;
        public long Characters;

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (!Armed || !command.CommandText.TrimStart().StartsWith("SELECT", StringComparison.OrdinalIgnoreCase)) return result;
            await using var copy = (SqliteCommand)command.Connection!.CreateCommand();
            copy.Transaction = (SqliteTransaction?)command.Transaction;
            copy.CommandText = command.CommandText;
            foreach (SqliteParameter parameter in command.Parameters) copy.Parameters.AddWithValue(parameter.ParameterName, parameter.Value);
            await using var reader = await copy.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                for (var column = 0; column < reader.FieldCount; column++)
                    if (reader.GetValue(column) is string text) Interlocked.Add(ref Characters, text.Length);
            return result;
        }
    }
}
