using System.Text.Json;
using GamesDatabase.Api.Domain.Entities;
using GamesDatabase.Api.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Xunit;

namespace GamesDatabase.Api.Tests;

public sealed class UserLanguageMigrationTests
{
    [Fact]
    public async Task Generated_language_migration_only_adds_a_nullable_preference_and_preserves_every_existing_table_and_sequence()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:"); await connection.OpenAsync();
        await using var db = new GamesDbContext(new DbContextOptionsBuilder<GamesDbContext>().UseSqlite(connection).Options);
        await DatabaseInitialization.InitializeAsync(db); Assert.False(db.Database.HasPendingModelChanges());
        var user = new User { Username = "Language migration fixture", Role = UserRole.Admin, UseScoreColors = true, ScoreProvider = "OpenCritic", TutorialEnabled = true, SteamId = "76561198000000000" };
        db.Users.Add(user); await db.SaveChangesAsync();
        var status = new GameStatus { UserId = user.Id, Name = "Fixture backlog" }; db.GameStatuses.Add(status); await db.SaveChangesAsync();
        var game = new Game { UserId = user.Id, StatusId = status.Id, Name = "Retained fixture", Grade = 0, Story = 0, Completion = 90, Critic = 88, CriticProvider = "Metacritic", Comment = "Keep fixture notes", Favorite = true };
        db.Games.Add(game); await db.SaveChangesAsync();
        var deleted = new Game { UserId = user.Id, StatusId = status.Id, Name = "Deleted highest ID" }; db.Games.Add(deleted); await db.SaveChangesAsync(); var highest = deleted.Id; db.Games.Remove(deleted); await db.SaveChangesAsync();
        db.MetadataAutofillJobs.Add(new MetadataAutofillJob { UserId = user.Id, ClientRequestId = Guid.NewGuid(), RequestHash = new string('a', 64), State = "completed", ItemsJson = "[]" }); await db.SaveChangesAsync();

        async Task<string> Snapshot(bool ignoreSteamWishlistSchema = false)
        {
            var tables = new List<string>();
            await using (var names = connection.CreateCommand())
            {
                names.CommandText = ignoreSteamWishlistSchema
                    ? "SELECT name FROM sqlite_master WHERE type='table' AND name NOT IN ('__EFMigrationsHistory','__EFMigrationsLock') AND name NOT LIKE 'steam_wishlist_%' ORDER BY name"
                    : "SELECT name FROM sqlite_master WHERE type='table' AND name NOT IN ('__EFMigrationsHistory','__EFMigrationsLock') ORDER BY name";
                await using var reader = await names.ExecuteReaderAsync(); while (await reader.ReadAsync()) tables.Add(reader.GetString(0));
            }
            var snapshot = new SortedDictionary<string, string>(StringComparer.Ordinal);
            foreach (var table in tables)
            {
                await using var rows = connection.CreateCommand(); rows.CommandText = "SELECT * FROM \"" + table.Replace("\"", "\"\"") + "\"";
                await using var reader = await rows.ExecuteReaderAsync(); var values = new List<string>();
                while (await reader.ReadAsync())
                {
                    if (ignoreSteamWishlistSchema && table == "sqlite_sequence" &&
                        (reader.GetString(0).StartsWith("steam_wishlist_", StringComparison.Ordinal)
                            // Reverting the later session columns rebuilds this empty table and leaves its counter behind.
                            || reader.GetString(0) == "refresh_token"))
                        continue;
                    var fields = new SortedDictionary<string, object?>(StringComparer.Ordinal);
                    for (var index = 0; index < reader.FieldCount; index++)
                        if (table != "user" || reader.GetName(index) != "preferred_language") fields[reader.GetName(index)] = reader.IsDBNull(index) ? null : reader.GetValue(index);
                    values.Add(JsonSerializer.Serialize(fields));
                }
                values.Sort(StringComparer.Ordinal); snapshot[table] = JsonSerializer.Serialize(values);
            }
            return JsonSerializer.Serialize(snapshot);
        }

        // Later wishlist migrations intentionally add independent tables after the language migration.
        // Exclude those additive schemas while asserting that the historical migration preserves all prior data.
        var latest = await Snapshot(ignoreSteamWishlistSchema: true); var migrator = db.GetService<IMigrator>();
        const string languageMigration = "20261127141118_AddUserPreferredLanguage";
        await migrator.MigrateAsync(languageMigration);
        var before = await Snapshot();
        for (var pass = 0; pass < 2; pass++)
        {
            await migrator.MigrateAsync("20261127115001_AddMetadataAutofillJobs"); Assert.Equal(before, await Snapshot());
            await migrator.MigrateAsync(languageMigration); db.ChangeTracker.Clear(); Assert.Equal(before, await Snapshot());
            Assert.Null(await db.Users.Select(item => item.PreferredLanguage).SingleAsync());
        }
        await migrator.MigrateAsync(); db.ChangeTracker.Clear(); Assert.Equal(latest, await Snapshot(ignoreSteamWishlistSchema: true));
        var next = new Game { UserId = user.Id, StatusId = status.Id, Name = "After language migration" }; db.Games.Add(next); await db.SaveChangesAsync(); Assert.True(next.Id > highest);
        await using var check = connection.CreateCommand(); check.CommandText = "PRAGMA integrity_check"; Assert.Equal("ok", await check.ExecuteScalarAsync());
        check.CommandText = "PRAGMA foreign_key_check"; await using var errors = await check.ExecuteReaderAsync(); Assert.False(await errors.ReadAsync());
    }
}
