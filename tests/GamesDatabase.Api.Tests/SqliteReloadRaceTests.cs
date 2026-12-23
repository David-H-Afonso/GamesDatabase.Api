using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using GamesDatabase.Api.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace GamesDatabase.Api.Tests;

/// <summary>
/// Production, 2026-12-23: a game was created and its status changed at once while the
/// playlists and Home were reloading. The save returned 503 and nothing was applied.
/// </summary>
public sealed class SqliteReloadRaceTests(GamesDatabaseApiFactory factory) : IClassFixture<GamesDatabaseApiFactory>
{
    [Theory]
    [InlineData("PUT")]
    [InlineData("PATCH")]
    public async Task Status_change_right_after_creation_is_saved_while_lists_reload(string method)
    {
        var client = await SignedInClientAsync();
        var rows = (await client.GetFromJsonAsync<JsonElement>("/api/home/config")).GetProperty("rows");

        for (var round = 0; round < 10; round++)
        {
            var id = await CreateGameAsync(client, $"Reload race {method} {round}");
            var reads = new[]
            {
                client.GetAsync("/api/playlists"),
                client.PostAsJsonAsync("/api/home/rows/resolve", new { rows }),
            };
            var saved = await ChangeStatusAsync(client, method, id);

            Assert.True(saved.IsSuccessStatusCode, $"{method} returned {(int)saved.StatusCode}");
            Assert.All(await Task.WhenAll(reads), read => Assert.Equal(HttpStatusCode.OK, read.StatusCode));
            await AssertSavedOnceAsync(client, id);
        }
    }

    [Theory]
    [InlineData("PUT")]
    [InlineData("PATCH")]
    public async Task Status_change_is_saved_while_a_read_is_still_open(string method)
    {
        var client = await SignedInClientAsync();
        var id = await CreateGameAsync(client, $"Open read {method}");

        // The same overlap without depending on timing: a read that has not finished yet.
        await using var scope = factory.Services.CreateAsyncScope();
        var path = scope.ServiceProvider.GetRequiredService<GamesDbContext>().Database.GetConnectionString();
        await using var reader = new SqliteConnection(path);
        await reader.OpenAsync();
        await using var command = reader.CreateCommand();
        command.CommandText = "BEGIN; SELECT COUNT(*) FROM game;";
        await command.ExecuteScalarAsync();

        var saved = await ChangeStatusAsync(client, method, id);

        command.CommandText = "COMMIT;";
        await command.ExecuteNonQueryAsync();
        Assert.True(saved.IsSuccessStatusCode, $"{method} returned {(int)saved.StatusCode}");
        await AssertSavedOnceAsync(client, id);
    }

    private async Task<HttpClient> SignedInClientAsync()
    {
        factory.StartFromExistingDatabaseFile();
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await factory.CreateWebTokenAsync("HouseholdUserA"));
        return client;
    }

    private async Task<int> CreateGameAsync(HttpClient client, string name)
    {
        var response = await client.PostAsJsonAsync("/api/games", new { name, statusId = factory.UserAInitialStatusId });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetInt32();
    }

    private Task<HttpResponseMessage> ChangeStatusAsync(HttpClient client, string method, int id) => method == "PUT"
        ? client.PutAsJsonAsync($"/api/games/{id}", new { statusId = factory.UserAAlternateStatusId })
        : client.PatchAsJsonAsync($"/api/games/{id}/status", new { statusId = factory.UserAAlternateStatusId });

    private async Task AssertSavedOnceAsync(HttpClient client, int id)
    {
        var game = await client.GetFromJsonAsync<JsonElement>($"/api/games/{id}");
        Assert.Equal(factory.UserAAlternateStatusId, game.GetProperty("statusId").GetInt32());
        var history = await client.GetFromJsonAsync<JsonElement>($"/api/games/{id}/history?pageSize=50");
        Assert.Single(history.GetProperty("data").EnumerateArray(), entry =>
            entry.GetProperty("field").GetString() == "Status" && entry.GetProperty("actionType").GetString() != "Created");
    }
}
