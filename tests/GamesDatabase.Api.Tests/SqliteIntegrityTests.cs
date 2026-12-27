using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using GamesDatabase.Api.Application.Interfaces;
using GamesDatabase.Api.Domain.Entities;
using GamesDatabase.Api.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace GamesDatabase.Api.Tests;

public sealed class SqliteIntegrityTests(GamesDatabaseApiFactory factory) : IClassFixture<GamesDatabaseApiFactory>
{
    private sealed record Fixture(int UserId, int GameId, int StatusId, HttpClient Client);

    private async Task<Fixture> Owner()
    {
        var client = factory.CreateClient();
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<GamesDbContext>();
        var owner = new User { Username = "Integrity-" + Guid.NewGuid().ToString("N"), Role = UserRole.Standard };
        db.Users.Add(owner); await db.SaveChangesAsync();
        var status = new GameStatus { UserId = owner.Id, Name = "Fixture backlog" };
        db.GameStatuses.Add(status); await db.SaveChangesAsync();
        var game = new Game { UserId = owner.Id, StatusId = status.Id, Name = "Integrity fixture", Comment = "original" };
        db.Games.Add(game); await db.SaveChangesAsync();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", scope.ServiceProvider.GetRequiredService<IAuthService>().GenerateToken(owner));
        return new(owner.Id, game.Id, status.Id, client);
    }

    private async Task<T> Query<T>(Func<GamesDbContext, Task<T>> read)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        return await read(scope.ServiceProvider.GetRequiredService<GamesDbContext>());
    }

    /// <summary>Makes the next matching write fail inside SQLite, as a lock or a crash would.</summary>
    private async Task<IAsyncDisposable> FailWrites<TEntity>(string operation)
    {
        var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<GamesDbContext>();
        var table = db.Model.FindEntityType(typeof(TEntity))!.GetTableName();
        var trigger = "fixture_fail_" + Guid.NewGuid().ToString("N");
#pragma warning disable EF1002 // Identifiers come from the model and this fixture only.
        await db.Database.ExecuteSqlRawAsync($"CREATE TRIGGER {trigger} BEFORE {operation} ON \"{table}\" BEGIN SELECT RAISE(ABORT, 'fixture failure'); END;");
        return new Cleanup(async () =>
        {
            await db.Database.ExecuteSqlRawAsync($"DROP TRIGGER {trigger};");
            await scope.DisposeAsync();
        });
#pragma warning restore EF1002
    }

    private sealed class Cleanup(Func<Task> action) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync() => await action();
    }

    [Fact]
    public async Task Startup_uses_write_ahead_logging_and_a_native_busy_timeout()
    {
        using var client = factory.CreateClient();
        var (journal, timeout) = await Query(async db =>
        {
            await db.Database.OpenConnectionAsync();
            await using var command = db.Database.GetDbConnection().CreateCommand();
            command.CommandText = "PRAGMA journal_mode;";
            var mode = (string)(await command.ExecuteScalarAsync())!;
            command.CommandText = "PRAGMA busy_timeout;";
            return (mode, Convert.ToInt32(await command.ExecuteScalarAsync()));
        });
        Assert.Equal("wal", journal);
        Assert.Equal(SqliteBusyTimeoutInterceptor.BusyTimeoutMilliseconds, timeout);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task One_row_save_waits_for_a_reader_only_with_the_busy_timeout(bool intercepted)
    {
        var path = Path.Combine(Path.GetTempPath(), $"gamesdatabase-busy-{Guid.NewGuid():N}.db");
        var source = $"Data Source={path};Pooling=False";
        try
        {
            var options = new DbContextOptionsBuilder<GamesDbContext>().UseSqlite(source);
            if (intercepted) options.AddInterceptors(new SqliteBusyTimeoutInterceptor());
            await using var db = new GamesDbContext(options.Options);
            await db.Database.EnsureCreatedAsync();
            var user = new User { Username = "Busy fixture", Role = UserRole.Standard };
            db.Users.Add(user); await db.SaveChangesAsync();

            // A rollback-journal reader, like a slow list request against an existing installation.
            await using var reader = new SqliteConnection(source);
            await reader.OpenAsync();
            await using var command = reader.CreateCommand();
            command.CommandText = "PRAGMA journal_mode = DELETE;";
            await command.ExecuteScalarAsync();
            command.CommandText = "BEGIN; SELECT COUNT(*) FROM sqlite_master;";
            await command.ExecuteScalarAsync();
            var release = Task.Run(async () =>
            {
                await Task.Delay(700);
                await using var end = reader.CreateCommand();
                end.CommandText = "COMMIT;";
                await end.ExecuteNonQueryAsync();
            });

            user.Username = "Busy fixture saved";
            if (intercepted)
            {
                await db.SaveChangesAsync();
            }
            else
            {
                var error = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
                Assert.Equal(5, Assert.IsType<SqliteException>(error.InnerException).SqliteErrorCode);
            }
            await release;
            Assert.Equal(intercepted ? "Busy fixture saved" : "Busy fixture", await db.Users.AsNoTracking().Select(item => item.Username).SingleAsync());
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task Failed_history_write_leaves_the_game_unchanged()
    {
        var owner = await Owner();
        await using (await FailWrites<GameHistoryEntry>("INSERT"))
        {
            var response = await owner.Client.PutAsJsonAsync($"/api/games/{owner.GameId}", new { comment = "changed" });
            Assert.False(response.IsSuccessStatusCode);
        }
        Assert.Equal("original", await Query(db => db.Games.Where(game => game.Id == owner.GameId).Select(game => game.Comment).SingleAsync()));

        Assert.Equal(HttpStatusCode.NoContent, (await owner.Client.PutAsJsonAsync($"/api/games/{owner.GameId}", new { comment = "changed" })).StatusCode);
        Assert.Equal(1, await Query(db => db.GameHistoryEntries.CountAsync(entry => entry.GameId == owner.GameId && entry.NewValue == "changed")));
    }

    [Fact]
    public async Task Failed_delete_leaves_no_deletion_history()
    {
        var owner = await Owner();
        await using (await FailWrites<Game>("DELETE"))
        {
            var response = await owner.Client.DeleteAsync($"/api/games/{owner.GameId}");
            Assert.False(response.IsSuccessStatusCode);
        }
        Assert.True(await Query(db => db.Games.AnyAsync(game => game.Id == owner.GameId)));
        Assert.False(await Query(db => db.GameHistoryEntries.AnyAsync(entry => entry.UserId == owner.UserId && entry.ActionType == "Deleted")));
    }

    [Fact]
    public async Task Failed_renumbering_keeps_the_playlist_item()
    {
        var owner = await Owner();
        var ids = await Query(async db =>
        {
            var second = new Game { UserId = owner.UserId, StatusId = owner.StatusId, Name = "Second integrity fixture" };
            db.Games.Add(second); await db.SaveChangesAsync();
            var playlist = new Playlist { UserId = owner.UserId, Name = "Integrity list", Items = { new PlaylistItem { GameId = owner.GameId, Position = 1 }, new PlaylistItem { GameId = second.Id, Position = 2 } } };
            db.Playlists.Add(playlist); await db.SaveChangesAsync();
            return (Playlist: playlist.Id, First: playlist.Items.Single(item => item.Position == 1).Id);
        });
        await using (await FailWrites<PlaylistItem>("UPDATE"))
        {
            var response = await owner.Client.DeleteAsync($"/api/playlists/{ids.Playlist}/items/{ids.First}");
            Assert.False(response.IsSuccessStatusCode);
        }
        Assert.Equal(new[] { 1, 2 }, await Query(db => db.PlaylistItems.Where(item => item.PlaylistId == ids.Playlist).OrderBy(item => item.Position).Select(item => item.Position).ToArrayAsync()));
    }

    [Fact]
    public async Task Failed_rotation_keeps_the_refresh_token_usable()
    {
        var owner = await Owner();
        await using var scope = factory.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<GamesDbContext>();
        var token = (await scope.ServiceProvider.GetRequiredService<IAuthService>().StartSessionAsync(await context.Users.SingleAsync(user => user.Id == owner.UserId))).RefreshToken;
        await using (await FailWrites<RefreshToken>("INSERT"))
        {
            await using var failing = factory.Services.CreateAsyncScope();
            await Assert.ThrowsAsync<DbUpdateException>(() => failing.ServiceProvider.GetRequiredService<IAuthService>().RefreshAccessTokenAsync(token));
        }
        await using var retry = factory.Services.CreateAsyncScope();
        Assert.NotNull(await retry.ServiceProvider.GetRequiredService<IAuthService>().RefreshAccessTokenAsync(token));
        Assert.Equal(1, await Query(db => db.RefreshTokens.CountAsync(item => item.UserId == owner.UserId && !item.Revoked)));
    }
}
