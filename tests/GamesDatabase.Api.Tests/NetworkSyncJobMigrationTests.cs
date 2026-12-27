using GamesDatabase.Api.Domain.Entities;
using GamesDatabase.Api.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Xunit;

namespace GamesDatabase.Api.Tests;

public sealed class NetworkSyncJobMigrationTests
{
    [Fact]
    public async Task Upgrading_an_existing_database_only_adds_the_job_table_and_keeps_every_row()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:"); await connection.OpenAsync();
        await using var db = new GamesDbContext(new DbContextOptionsBuilder<GamesDbContext>().UseSqlite(connection).Options);
        await DatabaseInitialization.InitializeAsync(db);
        Assert.False(db.Database.HasPendingModelChanges());
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync("20261218172533_AddSteamWishlistAnalysisJobs");
        // Written as SQL because the current model already has columns this older schema lacks.
        await db.Database.ExecuteSqlRawAsync("INSERT INTO user (username, role, use_score_colors, score_provider, show_price_comparison_icon, created_at, updated_at) VALUES ('Upgrade fixture', 0, 0, 'Metacritic', 0, '2026-01-01 00:00:00', '2026-01-01 00:00:00')");
        var user = new { Id = await db.Users.Select(item => item.Id).SingleAsync() };
        var status = new GameStatus { UserId = user.Id, Name = "Kept status" }; db.GameStatuses.Add(status); await db.SaveChangesAsync();
        db.Games.Add(new Game { UserId = user.Id, StatusId = status.Id, Name = "Kept game", Comment = "Kept note" }); await db.SaveChangesAsync();
        async Task<List<string>> Tables() => await db.Database.SqlQueryRaw<string>("SELECT name || ':' || sql AS Value FROM sqlite_master WHERE type = 'table' ORDER BY name").ToListAsync();
        var before = await Tables();

        await migrator.MigrateAsync("20261224090230_AddNetworkSyncJobs"); db.ChangeTracker.Clear();

        var added = (await Tables()).Except(before).ToList();
        Assert.StartsWith("network_sync_job:", Assert.Single(added));
        await migrator.MigrateAsync();
        Assert.Equal("Kept note", (await db.Games.SingleAsync()).Comment);
        db.NetworkSyncJobs.Add(new NetworkSyncJob { UserId = user.Id, ActiveUserId = user.Id }); await db.SaveChangesAsync();
        db.NetworkSyncJobs.Add(new NetworkSyncJob { UserId = user.Id, ActiveUserId = user.Id });
        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        db.ChangeTracker.Clear();
        db.Users.Remove(await db.Users.SingleAsync()); await db.SaveChangesAsync();
        Assert.Empty(await db.NetworkSyncJobs.ToListAsync());
    }

    [Fact]
    public async Task The_chain_can_be_reverted_past_the_artwork_dismissals_and_applied_again()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:"); await connection.OpenAsync();
        await using var db = new GamesDbContext(new DbContextOptionsBuilder<GamesDbContext>().UseSqlite(connection).Options);
        await DatabaseInitialization.InitializeAsync(db);
        var migrator = db.GetService<IMigrator>();
        var earlier = db.Database.GetMigrations().TakeWhile(name => !name.EndsWith("_AddSteamGridDbArtworkDismissals", StringComparison.Ordinal)).Last();

        await migrator.MigrateAsync(earlier);
        await migrator.MigrateAsync();

        Assert.Empty(await db.Database.GetPendingMigrationsAsync());
        Assert.Empty(await db.SteamGridDbArtworkDismissals.ToListAsync());
    }
}
