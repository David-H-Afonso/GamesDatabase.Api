using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;
using GamesDatabase.Api.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Xunit;
using Xunit.Abstractions;
using static GamesDatabase.Api.Tests.FullBackupFixture;

namespace GamesDatabase.Api.Tests;

/// <summary>A large library: everyday writes must keep working while its copy is made and restored.</summary>
public sealed class FullBackupLoadTests(ITestOutputHelper output) : IDisposable
{
    private const int Games = 2_000, Achievements = 20_000, History = 10_000;
    private readonly GamesDatabaseApiFactory factory = new();

    public void Dispose() => factory.Dispose();

    [Fact]
    public async Task Creating_games_and_changing_status_work_while_a_large_copy_is_exported_and_restored()
    {
        var source = await ClientAsync(factory, "Large");
        await WithUserAsync(factory, "Large", async (db, userId) =>
        {
            var status = db.GameStatuses.Add(new GameStatus { UserId = userId, Name = "Large status" }).Entity;
            await db.SaveChangesAsync();
            var games = Enumerable.Range(0, Games).Select(i => new Game { UserId = userId, StatusId = status.Id, Name = $"Large game {i}", SteamAppId = 1000 + i, Comment = new string('x', 200), Logo = $"https://images.invalid/{i}/logo.png" }).ToList();
            db.Games.AddRange(games);
            await db.SaveChangesAsync();
            db.SteamAchievements.AddRange(Enumerable.Range(0, Achievements).Select(i => new SteamAchievement { UserId = userId, GameId = games[i % Games].Id, SteamAppId = 1000 + i % Games, ApiName = $"ACH_{i}", DisplayName = $"Achievement {i}", Description = "Do the synthetic thing", IconUrl = "https://images.invalid/a.png" }));
            db.GameHistoryEntries.AddRange(Enumerable.Range(0, History).Select(i => new GameHistoryEntry { UserId = userId, GameId = games[i % Games].Id, GameName = games[i % Games].Name, ActionType = "Updated", Field = "Grade", NewValue = i.ToString(), ChangedAt = DateTime.UtcNow.AddSeconds(-i) }));
            return await db.SaveChangesAsync();
        });
        var target = await ClientAsync(factory, "LargeTarget");
        var statusId = await WithUserAsync(factory, "LargeTarget", async (db, userId) =>
        {
            var status = db.GameStatuses.Add(new GameStatus { UserId = userId, Name = "Everyday" }).Entity;
            await db.SaveChangesAsync();
            return status.Id;
        });

        byte[] copy = [];
        await WhileWritingAsync("export", source, await WithUserAsync(factory, "Large", (db, userId) => db.GameStatuses.Where(s => s.UserId == userId).Select(s => s.Id).FirstAsync()),
            async () => copy = await source.GetByteArrayAsync("/api/DataExport/full"));
        output.WriteLine($"copy: {copy.Length / 1024 / 1024.0:F1} MB");

        foreach (var run in new[] { "restore into empty", "restore again" })
        {
            using var form = new MultipartFormDataContent { { new ByteArrayContent(copy), "csvFile", "large.csv" } };
            var confirmation = "";
            await WhileWritingAsync($"summary of {run}", target, statusId, async () =>
            {
                var preview = await target.PostAsync("/api/DataExport/full/preview", form);
                Assert.True(preview.IsSuccessStatusCode, await preview.Content.ReadAsStringAsync());
            });
            // Those writes made the summary stale: confirm a fresh one, and write once the import holds the database.
            var fresh = await target.PostAsync("/api/DataExport/full/preview", form);
            confirmation = (await fresh.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("confirmation").GetString()!;
            await WhileWritingAsync(run, target, statusId, async () =>
            {
                var response = await target.ConfirmImportAsync("/api/DataExport/full", form, confirmation);
                Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
            }, TimeSpan.FromSeconds(1.5));
        }

        var restored = await WithUserAsync(factory, "LargeTarget", async (db, userId) => (
            Games: await db.Games.CountAsync(g => g.UserId == userId && g.Name.StartsWith("Large game")),
            Achievements: await db.SteamAchievements.CountAsync(a => a.UserId == userId),
            History: await db.GameHistoryEntries.CountAsync(h => h.UserId == userId && h.Field == "Grade" && h.GameName.StartsWith("Large game"))));
        Assert.Equal((Games, Achievements, History), restored);
    }

    private async Task WhileWritingAsync(string label, HttpClient client, int statusId, Func<Task> operation, TimeSpan delay = default)
    {
        var clock = Stopwatch.StartNew();
        var running = operation();
        await Task.Delay(delay);
        var writes = 0;
        var slowest = 0L;
        do
        {
            var write = Stopwatch.StartNew();
            var created = await client.PostAsJsonAsync("/api/games", new { creationRequestId = Guid.NewGuid(), name = $"During {label} {writes}", statusId });
            Assert.True(created.IsSuccessStatusCode, $"{label}: create answered {(int)created.StatusCode}");
            var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetInt32();
            var changed = await client.PatchAsJsonAsync($"/api/games/{id}/status", new { statusId });
            Assert.True(changed.IsSuccessStatusCode, $"{label}: status change answered {(int)changed.StatusCode}");
            slowest = Math.Max(slowest, write.ElapsedMilliseconds);
            writes++;
        }
        while (!running.IsCompleted);
        await running;
        output.WriteLine($"{label}: {clock.ElapsedMilliseconds} ms, {writes} create+status, slowest pair {slowest} ms");
    }
}
