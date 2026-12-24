using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using GamesDatabase.Api.Contracts;
using GamesDatabase.Api.Domain.Entities;
using GamesDatabase.Api.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace GamesDatabase.Api.Tests;

public sealed class ReplayViewPersistenceTests : IDisposable
{
    private readonly GamesDatabaseApiFactory factory = new();

    public void Dispose() => factory.Dispose();

    [Fact]
    public async Task A_saved_view_keeps_its_replay_filter_and_applies_it()
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await factory.CreateWebTokenAsync("HouseholdUserA"));
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<GamesDbContext>();
            var userId = (await db.Users.SingleAsync(user => user.Username == "HouseholdUserA")).Id;
            var statusId = (await db.GameStatuses.FirstAsync(status => status.UserId == userId)).Id;
            var type = db.GameReplayTypes.Add(new GameReplayType { UserId = userId, Name = "View replay" }).Entity;
            foreach (var (name, grade) in new[] { ("Replayed high", 90), ("Replayed low", 20) })
                db.GameReplays.Add(new GameReplay { UserId = userId, ReplayType = type, Grade = grade, Game = new Game { UserId = userId, StatusId = statusId, Name = name } });
            await db.SaveChangesAsync();
        }
        var configuration = new ViewConfiguration
        {
            FilterGroups = [new FilterGroup { Filters = [new ViewFilter { Field = FilterField.ReplayGrade, Operator = FilterOperator.GreaterThan, Value = 50 }] }],
        };

        var response = await client.PostAsJsonAsync("/api/gameviews", new GameViewCreateDto { Name = "Good replays", Configuration = configuration });
        response.EnsureSuccessStatusCode();
        var id = (await response.Content.ReadFromJsonAsync<GameViewDto>())!.Id;

        var saved = (await client.GetFromJsonAsync<GameViewDto>($"/api/gameviews/{id}"))!.Configuration.FilterGroups.Single().Filters.Single();
        Assert.Equal((FilterField.ReplayGrade, FilterOperator.GreaterThan, "50"), (saved.Field, saved.Operator, saved.Value!.ToString()));
        var page = await client.GetFromJsonAsync<JsonElement>($"/api/games?viewId={id}");
        Assert.Equal(["Replayed high"], page.GetProperty("data").EnumerateArray().Select(game => game.GetProperty("name").GetString()!));
    }
}
