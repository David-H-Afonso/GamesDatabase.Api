using System.Net;
using System.Text;
using GamesDatabase.Api.Domain.Entities;
using GamesDatabase.Api.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using static GamesDatabase.Api.Tests.FullBackupFixture;

namespace GamesDatabase.Api.Tests;

/// <summary>A full copy restored into an empty instance. Synthetic data only.</summary>
public sealed class FullBackupRoundTripTests : IAsyncLifetime
{
    private GamesDatabaseApiFactory source = null!;
    private GamesDatabaseApiFactory target = null!;
    private byte[] copy = [];
    private List<string> original = [];

    public async Task InitializeAsync()
    {
        source = new GamesDatabaseApiFactory();
        var owner = await ClientAsync(source, Source);
        await FillAsync(source, Source);
        original = await DescribeAsync(source, Source);
        copy = await owner.GetByteArrayAsync("/api/DataExport/full");
        target = new GamesDatabaseApiFactory();
    }

    public Task DisposeAsync()
    {
        source.Dispose();
        target.Dispose();
        return Task.CompletedTask;
    }

    [Fact]
    public async Task An_empty_instance_gets_back_every_row_column_and_relation()
    {
        var client = await ClientAsync(target, "Restored");

        var response = await ImportAsync(client, copy);

        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        Assert.Equal(original, await DescribeAsync(target, "Restored"));
    }

    [Fact]
    public async Task Unknown_wishlist_source_and_decision_data_survive_a_full_copy()
    {
        var client = await ClientAsync(target, "Restored");
        (await ImportAsync(client, copy)).EnsureSuccessStatusCode();
        await WithUserAsync(target, "Restored", async (db, userId) =>
        {
            var item = await db.SteamWishlistItems.SingleAsync(x => x.UserId == userId && x.SteamAppId == 400);
            Assert.Contains("futureDecision", item.DecisionJson);
            var jobs = await db.SteamWishlistAnalysisJobs.Where(x => x.UserId == userId).ToListAsync();
            Assert.All(jobs, job => Assert.Contains("futureObservation", job.ItemsJson));
            return 0;
        });
        var response = await client.GetStringAsync("/api/steam/wishlist/observations?country=ES");
        Assert.DoesNotContain("old-source", response);
        Assert.DoesNotContain("futureObservation", response);
    }

    [Fact]
    public async Task Same_server_other_account_can_have_the_same_session_ids()
    {
        var client = await ClientAsync(source, "Other");
        (await ImportAsync(client, copy)).EnsureSuccessStatusCode();
        Assert.Equal(original.Where(x => x.StartsWith("CompanionSession:", StringComparison.Ordinal)),
            (await DescribeAsync(source, "Other")).Where(x => x.StartsWith("CompanionSession:", StringComparison.Ordinal)));
        Assert.Equal(original, await DescribeAsync(source, Source));
    }

    [Fact]
    public async Task Older_copy_merges_sessions_without_shortening_or_overwriting_conflicting_identity()
    {
        var client = await ClientAsync(target, "Restored");
        (await ImportAsync(client, copy)).EnsureSuccessStatusCode();
        await WithUserAsync(target, "Restored", async (db, userId) =>
        {
            var sessions = await db.CompanionSessions.Where(x => x.UserId == userId).OrderBy(x => x.SessionId).ToListAsync();
            sessions[0].EndUnixSeconds = 1500; sessions[0].DurationSeconds = 333;
            sessions[1].Name = "Kept";
            sessions[1].GameId = sessions[0].GameId;
            sessions[1].DurationSeconds = 77;
            sessions[2].SourceGameId = "different"; sessions[2].Name = "Conflict";
            return await db.SaveChangesAsync();
        });
        (await ImportAsync(client, copy)).EnsureSuccessStatusCode();
        await WithUserAsync(target, "Restored", async (db, userId) =>
        {
            var sessions = await db.CompanionSessions.AsNoTracking().Where(x => x.UserId == userId).OrderBy(x => x.SessionId).ToListAsync();
            Assert.Equal(1500, sessions[0].EndUnixSeconds);
            Assert.Equal(333, sessions[0].DurationSeconds);
            Assert.Equal("Kept", sessions[1].Name);
            Assert.Equal(77, sessions[1].DurationSeconds);
            Assert.Equal(sessions[0].GameId, sessions[1].GameId);
            Assert.Equal("different", sessions[2].SourceGameId);
            Assert.Equal("Conflict", sessions[2].Name);
            return 0;
        });
    }

    [Fact]
    public async Task A_newer_copied_end_and_game_extend_the_stored_session()
    {
        var client = await ClientAsync(target, "Restored");
        await WithUserAsync(target, "Restored", async (db, userId) =>
        {
            db.CompanionSessions.Add(new CompanionSession
            {
                UserId = userId, SessionId = Guid.Parse("00000000-0000-4000-8000-000000000001"),
                Source = "steam", SourceGameId = "1", Name = "Old", StartUnixSeconds = 1000,
                EndUnixSeconds = null, DurationSeconds = 0
            });
            return await db.SaveChangesAsync();
        });
        (await ImportAsync(client, copy)).EnsureSuccessStatusCode();
        await WithUserAsync(target, "Restored", async (db, userId) =>
        {
            var session = await db.CompanionSessions.SingleAsync(x => x.UserId == userId && x.SourceGameId == "1");
            Assert.Equal(1100, session.EndUnixSeconds);
            Assert.Equal(100, session.DurationSeconds);
            Assert.Equal("Linked", session.Name);
            Assert.NotNull(session.GameId);
            Assert.Equal("Twin", (await db.Games.SingleAsync(x => x.Id == session.GameId && x.UserId == userId)).Name);
            return 0;
        });
    }

    [Fact]
    public async Task A_copy_without_sessions_keeps_existing_sessions()
    {
        var empty = await ClientAsync(source, "OldCopy");
        var oldCopy = await empty.GetByteArrayAsync("/api/DataExport/full");
        var client = await ClientAsync(target, "Restored");
        (await ImportAsync(client, copy)).EnsureSuccessStatusCode();
        var before = await WithUserAsync(target, "Restored", async (db, userId) =>
            await db.CompanionSessions.AsNoTracking().Where(x => x.UserId == userId).OrderBy(x => x.SessionId).Select(x => x.SessionId).ToListAsync());
        (await ImportAsync(client, oldCopy)).EnsureSuccessStatusCode();
        var after = await WithUserAsync(target, "Restored", async (db, userId) =>
            await db.CompanionSessions.AsNoTracking().Where(x => x.UserId == userId).OrderBy(x => x.SessionId).Select(x => x.SessionId).ToListAsync());
        Assert.Equal(before, after);
    }

    [Fact]
    public async Task Copy_contains_sessions_but_no_device_credentials()
    {
        await WithUserAsync(source, Source, async (db, userId) =>
        {
            db.CompanionGrants.Add(new CompanionGrant
            {
                Id = Guid.NewGuid(), UserId = userId, DeviceName = "Synthetic device", Scopes = "sessions.write",
                RedirectUri = "http://127.0.0.1:1234/oauth/callback", CodeChallenge = "challenge-marker",
                CodeHash = "code-hash-marker", AccessTokenHash = "access-hash-marker", RefreshTokenHash = "refresh-hash-marker",
                PreviousRefreshTokenHash = "previous-hash-marker", RenewalKey = Encoding.UTF8.GetBytes("renewal-key-marker"),
                CodeExpiresAt = DateTime.UtcNow.AddMinutes(5), CreatedAt = DateTime.UtcNow
            });
            return await db.SaveChangesAsync();
        });
        var text = await (await ClientAsync(source, Source)).GetStringAsync("/api/DataExport/full");
        Assert.Contains("CompanionSession", text);
        Assert.DoesNotContain("hash-marker", text);
        Assert.DoesNotContain(Convert.ToBase64String(Encoding.UTF8.GetBytes("renewal-key-marker")), text);
        Assert.DoesNotContain("CompanionGrant", text);
    }

    [Fact]
    public async Task The_same_copy_twice_changes_nothing_the_second_time()
    {
        var client = await ClientAsync(target, "Restored");
        (await ImportAsync(client, copy)).EnsureSuccessStatusCode();
        var once = await DescribeAsync(target, "Restored");

        (await ImportAsync(client, copy)).EnsureSuccessStatusCode();

        Assert.Equal(once, await DescribeAsync(target, "Restored"));
    }

    [Fact]
    public async Task Restoring_over_the_source_account_changes_nothing()
    {
        (await ImportAsync(await ClientAsync(source, Source), copy)).EnsureSuccessStatusCode();

        Assert.Equal(original, await DescribeAsync(source, Source));
    }

    [Fact]
    public async Task A_stored_wishlist_decision_newer_than_the_copy_is_kept_and_an_older_one_is_updated()
    {
        var client = await ClientAsync(target, "Restored");
        (await ImportAsync(client, copy)).EnsureSuccessStatusCode();
        await DecideAsync(job => { job.ItemsJson = "[]"; job.UpdatedAt = job.UpdatedAt.AddDays(1); });

        (await ImportAsync(client, copy)).EnsureSuccessStatusCode();
        Assert.Equal("[]", await DecisionAsync());

        await DecideAsync(job => job.UpdatedAt = job.UpdatedAt.AddDays(-30));
        (await ImportAsync(client, copy)).EnsureSuccessStatusCode();
        Assert.Contains("Wished", await DecisionAsync());
    }

    [Fact]
    public async Task A_copy_without_a_usable_photo_keeps_the_stored_one()
    {
        var mine = Photo.Replace("iVBORw0KGgo=", "iVBORw0KGgoB");
        var client = await ClientAsync(target, "Restored");
        await WithUserAsync(target, "Restored", async (db, userId) =>
        {
            (await db.Users.SingleAsync(user => user.Id == userId)).AvatarUrl = mine;
            return await db.SaveChangesAsync();
        });
        var owner = await ClientAsync(source, Source);
        foreach (var unusable in new[] { null, "data:image/svg+xml;base64,PHN2Zz4=" })
        {
            await WithUserAsync(source, Source, async (db, userId) =>
            {
                (await db.Users.SingleAsync(user => user.Id == userId)).AvatarUrl = unusable;
                return await db.SaveChangesAsync();
            });
            (await ImportAsync(client, await owner.GetByteArrayAsync("/api/DataExport/full"))).EnsureSuccessStatusCode();
            Assert.Equal(mine, await WithUserAsync(target, "Restored", async (db, userId) => (await db.Users.AsNoTracking().SingleAsync(user => user.Id == userId)).AvatarUrl));
        }
    }

    [Fact]
    public async Task A_running_wishlist_analysis_stays_on_its_server()
    {
        await WithUserAsync(source, Source, async (db, userId) =>
        {
            db.SteamWishlistAnalysisJobs.Add(new() { UserId = userId, ActiveUserId = userId, ClientRequestId = Guid.NewGuid(), RequestHash = "running-marker", State = "running" });
            return await db.SaveChangesAsync();
        });

        var text = Encoding.UTF8.GetString(await (await ClientAsync(source, Source)).GetByteArrayAsync("/api/DataExport/full"));

        Assert.DoesNotContain("running-marker", text);
        Assert.Contains("manual:400:akp", text);
    }

    private Task<int> DecideAsync(Action<SteamWishlistAnalysisJob> change) => WithUserAsync(target, "Restored", async (db, userId) =>
    {
        change(await db.SteamWishlistAnalysisJobs.SingleAsync(job => job.UserId == userId && job.State == "manual"));
        return await db.SaveChangesAsync();
    });

    private Task<string> DecisionAsync() => WithUserAsync(target, "Restored", async (db, userId) =>
        (await db.SteamWishlistAnalysisJobs.AsNoTracking().SingleAsync(job => job.UserId == userId && job.State == "manual")).ItemsJson);

    [Theory]
    [InlineData(0.05)]
    [InlineData(0.3)]
    [InlineData(0.6)]
    [InlineData(0.95)]
    [InlineData(0.999)]
    public async Task A_half_cut_file_is_rejected_and_writes_nothing(double fraction) =>
        await RejectedAsync(copy[..(int)(copy.Length * fraction)]);

    [Fact]
    public async Task A_file_cut_between_two_rows_is_rejected_and_writes_nothing()
    {
        var text = Encoding.UTF8.GetString(copy);
        await RejectedAsync(Encoding.UTF8.GetBytes(text[..(text.LastIndexOf("\nData,", StringComparison.Ordinal) + 1)]));
    }

    [Fact]
    public async Task An_altered_file_is_rejected_and_writes_nothing()
    {
        var text = Encoding.UTF8.GetString(copy);
        Assert.Contains("Folder", text);
        await RejectedAsync(Encoding.UTF8.GetBytes(text.Replace("Folder", "Fo1der")));
    }

    [Fact]
    public async Task A_file_that_is_not_a_copy_is_rejected_and_writes_nothing()
    {
        var noise = new byte[4096];
        new Random(7).NextBytes(noise);
        await RejectedAsync(noise);
        await RejectedAsync(Encoding.UTF8.GetBytes("Type,Name\n"));
        await RejectedAsync(Encoding.UTF8.GetBytes("Nothing,here\n1,2\n"));
    }

    private async Task RejectedAsync(byte[] file)
    {
        var client = await ClientAsync(target, "Restored");
        var before = await DescribeAsync(target, "Restored");

        var response = await ImportAsync(client, file);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(before, await DescribeAsync(target, "Restored"));
    }

    private static async Task<HttpResponseMessage> ImportAsync(HttpClient client, byte[] file)
    {
        using var form = new MultipartFormDataContent { { new ByteArrayContent(file), "csvFile", "copy.csv" } };
        return await client.PostImportAsync("/api/DataExport/full", form);
    }

    [Fact]
    public void Every_table_is_either_copied_or_left_out_on_purpose()
    {
        using var scope = source.Services.CreateScope();
        var tables = scope.ServiceProvider.GetRequiredService<GamesDbContext>().Model.GetEntityTypes().Select(type => type.ClrType).ToHashSet();
        Assert.Empty(tables.Except(Included).Except(Excluded.Keys).Select(type => type.Name));
    }
}
