using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using GamesDatabase.Api.Domain.Entities;
using GamesDatabase.Api.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;
using static GamesDatabase.Api.Tests.FullBackupFixture;

namespace GamesDatabase.Api.Tests;

/// <summary>A full import shows what it will change, saves the current library first and can be taken back.</summary>
public sealed class GuardedImportTests : IDisposable
{
    private const string Owner = "Guarded";
    private const string Route = "/api/DataExport/full";
    private readonly GamesDatabaseApiFactory factory = new();

    public void Dispose() => factory.Dispose();

    [Fact]
    public async Task Undo_restores_overwritten_sessions_and_removes_added_sessions()
    {
        var source = await ClientAsync(factory, Source);
        await FillAsync(factory, Source);
        var copy = await source.GetByteArrayAsync(Route);
        var client = await ClientAsync(factory, Owner);
        await ChangeAsync(Owner, async (db, userId) =>
        {
            db.CompanionSessions.Add(new CompanionSession
            {
                UserId = userId, SessionId = Guid.Parse("00000000-0000-4000-8000-000000000001"),
                Source = "steam", SourceGameId = "1", Name = "Before", StartUnixSeconds = 1000,
                EndUnixSeconds = null, DurationSeconds = 0
            });
            await db.SaveChangesAsync();
        });
        var before = await DescribeAsync(factory, Owner);
        var preview = await PreviewAsync(client, copy);
        var counts = preview.GetProperty("tables").EnumerateArray().Single(x => x.GetProperty("table").GetString() == "CompanionSession");
        Assert.Equal(2, counts.GetProperty("added").GetInt32());
        Assert.Equal(1, counts.GetProperty("overwritten").GetInt32());
        Assert.Equal(HttpStatusCode.OK, (await ConfirmAsync(client, copy, preview)).StatusCode);
        await UndoAsync(client, Assert.Single(await ListAsync(client)).GetProperty("id").GetString()!);
        Assert.Equal(before, await DescribeAsync(factory, Owner));
    }

    [Fact]
    public async Task An_old_copy_is_announced_and_can_be_undone_after_importing_it()
    {
        var client = await ClientAsync(factory, Owner);
        await FillAsync(factory, Owner);
        var copy = await client.GetByteArrayAsync(Route);

        await Task.Delay(20);
        await ChangeAsync(Owner, async (db, userId) =>
        {
            var game = await db.Games.Where(g => g.UserId == userId).OrderBy(g => g.Id).FirstAsync();
            game.Comment = "Written after the copy";
            game.UpdatedAt = DateTime.UtcNow;
            await db.SaveChangesAsync();
        });
        var newer = await DescribeAsync(factory, Owner);

        var preview = await PreviewAsync(client, copy);
        Assert.NotEqual(JsonValueKind.Null, preview.GetProperty("copyDate").ValueKind);
        Assert.True(preview.GetProperty("overwritten").GetInt32() >= 1);
        Assert.True(preview.GetProperty("newerThanCopy").GetInt32() >= 1);
        // The summary writes nothing and saves no copy.
        Assert.Equal(newer, await DescribeAsync(factory, Owner));
        Assert.Empty(await ListAsync(client));

        var applied = await ConfirmAsync(client, copy, preview);
        Assert.Equal(HttpStatusCode.OK, applied.StatusCode);
        Assert.NotEqual(newer, await DescribeAsync(factory, Owner));
        var saved = Assert.Single(await ListAsync(client));

        await UndoAsync(client, saved.GetProperty("id").GetString()!);

        Assert.Equal(newer, await DescribeAsync(factory, Owner));
        Assert.Equal(2, (await ListAsync(client)).Count);
    }

    [Fact]
    public async Task An_old_copy_that_cannot_be_deleted_does_not_report_the_import_as_failed()
    {
        var client = await ClientAsync(factory, Owner);
        await FillAsync(factory, Owner);
        var copy = await client.GetByteArrayAsync(Route);
        for (var run = 0; run < 5; run++)
            Assert.Equal(HttpStatusCode.OK, (await ConfirmAsync(client, copy, await PreviewAsync(client, copy))).StatusCode);
        var locked = Directory.GetFiles(factory.ImportSafetyPath, "*", SearchOption.AllDirectories);
        Array.ForEach(locked, file => File.SetAttributes(file, FileAttributes.ReadOnly));
        try
        {
            var applied = await ConfirmAsync(client, copy, await PreviewAsync(client, copy));

            Assert.Equal(HttpStatusCode.OK, applied.StatusCode);
        }
        finally { Array.ForEach(locked.Where(File.Exists).ToArray(), file => File.SetAttributes(file, FileAttributes.Normal)); }
    }

    [Fact]
    public async Task A_steam_account_linked_to_another_user_is_not_copied()
    {
        var source = await ClientAsync(factory, Source);
        await ChangeAsync(Source, async (db, userId) =>
        {
            (await db.Users.SingleAsync(user => user.Id == userId)).SteamId = "76561190000000001";
            await db.SaveChangesAsync();
        });
        var copy = await source.GetByteArrayAsync(Route);
        var client = await ClientAsync(factory, Owner);

        var preview = await PreviewAsync(client, copy);
        var applied = await ConfirmAsync(client, copy, preview);

        Assert.Equal(HttpStatusCode.OK, applied.StatusCode);
        Assert.Contains("Steam link left out", preview.GetProperty("warnings").ToString());
        await ChangeAsync(Owner, async (db, userId) => Assert.Null((await db.Users.SingleAsync(user => user.Id == userId)).SteamId));
        await ChangeAsync(Source, async (db, userId) => Assert.Equal("76561190000000001", (await db.Users.SingleAsync(user => user.Id == userId)).SteamId));
    }

    [Fact]
    public async Task Undo_removes_only_what_the_import_added()
    {
        var source = await ClientAsync(factory, Source);
        await FillAsync(factory, Source);
        var copy = await source.GetByteArrayAsync(Route);
        var client = await ClientAsync(factory, Owner);
        await AddGameAsync(Owner, "Mine before");
        var before = await DescribeAsync(factory, Owner);

        var preview = await PreviewAsync(client, copy);
        Assert.True(preview.GetProperty("added").GetInt32() > 0);
        Assert.Equal(HttpStatusCode.OK, (await ConfirmAsync(client, copy, preview)).StatusCode);
        var id = Assert.Single(await ListAsync(client)).GetProperty("id").GetString()!;
        await AddGameAsync(Owner, "Mine after");

        await UndoAsync(client, id);

        await ChangeAsync(Owner, async (db, userId) =>
            Assert.Equal(["Mine after", "Mine before"], await db.Games.Where(g => g.UserId == userId).Select(g => g.Name).OrderBy(n => n).ToListAsync()));
        await ChangeAsync(Owner, async (db, userId) =>
        {
            db.Games.Remove(await db.Games.SingleAsync(g => g.UserId == userId && g.Name == "Mine after"));
            await db.SaveChangesAsync();
        });
        // Statuses the later game still needed are all that may remain; the games, plays and playlists are gone.
        var after = await DescribeAsync(factory, Owner);
        Assert.Equal(before, after);
    }

    [Fact]
    public async Task A_stale_confirmation_or_none_writes_nothing()
    {
        var client = await ClientAsync(factory, Owner);
        await FillAsync(factory, Owner);
        var copy = await client.GetByteArrayAsync(Route);
        var preview = await PreviewAsync(client, copy);
        await AddGameAsync(Owner, "Added while reading the summary");
        var changed = await DescribeAsync(factory, Owner);

        var stale = await ConfirmAsync(client, copy, preview);
        var unconfirmed = await client.PostAsync(Route, Form(copy));

        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, unconfirmed.StatusCode);
        Assert.Equal(changed, await DescribeAsync(factory, Owner));
        Assert.Empty(await ListAsync(client));
    }

    [Fact]
    public async Task Nothing_is_imported_when_the_previous_copy_cannot_be_saved()
    {
        var client = await ClientAsync(factory, Source);
        await FillAsync(factory, Source);
        var copy = await client.GetByteArrayAsync(Route);
        var other = await ClientAsync(factory, Owner);
        var before = await DescribeAsync(factory, Owner);
        var preview = await PreviewAsync(other, copy);
        // A file where the folder should be: nothing can be written inside it.
        await File.WriteAllTextAsync(factory.ImportSafetyPath, "not a folder");
        try
        {
            var response = await ConfirmAsync(other, copy, preview);

            Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
            Assert.Contains("safetyCopyFailed", await response.Content.ReadAsStringAsync());
            Assert.Equal(before, await DescribeAsync(factory, Owner));
        }
        finally { File.Delete(factory.ImportSafetyPath); }
    }

    [Fact]
    public async Task Copies_belong_to_their_account_and_only_the_last_five_stay()
    {
        var client = await ClientAsync(factory, Owner);
        await AddGameAsync(Owner, "Kept");
        var copy = await client.GetByteArrayAsync(Route);
        for (var i = 0; i < 6; i++)
            Assert.Equal(HttpStatusCode.OK, (await ConfirmAsync(client, copy, await PreviewAsync(client, copy))).StatusCode);

        var copies = await ListAsync(client);
        var id = copies[0].GetProperty("id").GetString()!;
        var stranger = await ClientAsync(factory, "Stranger");

        Assert.Equal(5, copies.Count);
        Assert.Empty(await ListAsync(stranger));
        Assert.Equal(HttpStatusCode.NotFound, (await stranger.GetAsync($"/api/DataExport/safety-copies/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await stranger.PostAsync($"/api/DataExport/safety-copies/{id}/preview", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/DataExport/safety-copies/..%2F..%2Fx")).StatusCode);
        Assert.Contains("Kept", await client.GetStringAsync($"/api/DataExport/safety-copies/{id}"));
    }

    [Fact]
    public async Task Only_the_latest_operation_can_be_undone_so_nothing_is_duplicated()
    {
        var source = await ClientAsync(factory, Source);
        await FillAsync(factory, Source);
        var copy = await source.GetByteArrayAsync(Route);
        var client = await ClientAsync(factory, Owner);
        async Task<string> LatestAsync() => (await ListAsync(client))[0].GetProperty("id").GetString()!;
        async Task<int> GamesAsync() => await WithUserAsync(factory, Owner, (db, userId) => db.Games.CountAsync(g => g.UserId == userId));

        await ConfirmAsync(client, copy, await PreviewAsync(client, copy));
        var imported = await GamesAsync();
        var first = await LatestAsync();
        await UndoAsync(client, first);
        await ConfirmAsync(client, copy, await PreviewAsync(client, copy));

        // The undo of the first import is no longer the latest: replaying it would add the games twice.
        var copies = await ListAsync(client);
        Assert.Equal([true, false, false], copies.Select(c => c.GetProperty("canUndo").GetBoolean()));
        foreach (var old in copies.Skip(1))
        {
            var response = await client.PostAsync($"/api/DataExport/safety-copies/{old.GetProperty("id").GetString()}/preview", null);
            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        }
        Assert.Equal(imported, await GamesAsync());

        await UndoAsync(client, await LatestAsync());
        await UndoAsync(client, await LatestAsync());
        Assert.Equal(imported, await GamesAsync());
    }

    [Fact]
    public async Task Rows_left_out_for_broken_references_are_reported()
    {
        var client = await ClientAsync(factory, Owner);
        await FillAsync(factory, Owner);
        await ChangeAsync(Owner, async (db, userId) =>
        {
            var game = await db.Games.Where(g => g.UserId == userId).Select(g => g.Id).FirstAsync();
            await db.Database.OpenConnectionAsync();
            await db.Database.ExecuteSqlRawAsync("PRAGMA foreign_keys = OFF");
            await db.Database.ExecuteSqlAsync($"UPDATE game_replay SET game_id = 999999 WHERE game_id = {game}");
            await db.Database.ExecuteSqlRawAsync("PRAGMA foreign_keys = ON");
        });

        var download = await client.GetAsync(Route);
        var rows = await client.GetFromJsonAsync<string[]>(Route + "/omissions");

        Assert.NotEmpty(rows!);
        Assert.Equal(rows!.Length.ToString(), Assert.Single(download.Headers.GetValues("X-Export-Omitted-Count")));
        var preview = await PreviewAsync(client, await download.Content.ReadAsByteArrayAsync());
        Assert.Equal(rows.Length, preview.GetProperty("omittedInCopy").GetInt32());
        Assert.Equal(rows.Length, preview.GetProperty("omittedNow").GetArrayLength());
    }

    private Task ChangeAsync(string user, Func<GamesDbContext, int, Task> action) =>
        WithUserAsync(factory, user, async (db, userId) => { await action(db, userId); return 0; });

    private Task AddGameAsync(string user, string name) => ChangeAsync(user, async (db, userId) =>
    {
        var status = await db.GameStatuses.FirstOrDefaultAsync(s => s.UserId == userId)
            ?? db.GameStatuses.Add(new GameStatus { UserId = userId, Name = "Backlog" }).Entity;
        await db.SaveChangesAsync();
        db.Games.Add(new Game { UserId = userId, StatusId = status.Id, Name = name });
        await db.SaveChangesAsync();
    });

    private static MultipartFormDataContent Form(byte[] copy) => new() { { new ByteArrayContent(copy), "csvFile", "copy.csv" } };

    private static async Task<JsonElement> PreviewAsync(HttpClient client, byte[] copy)
    {
        var response = await client.PostAsync(Route + "/preview", Form(copy));
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private static Task<HttpResponseMessage> ConfirmAsync(HttpClient client, byte[] copy, JsonElement preview)
    {
        var form = Form(copy);
        form.Add(new StringContent(preview.GetProperty("confirmation").GetString()!), "confirmation");
        return client.PostAsync(Route, form);
    }

    private static async Task<List<JsonElement>> ListAsync(HttpClient client) =>
        (await client.GetFromJsonAsync<List<JsonElement>>("/api/DataExport/safety-copies"))!;

    private static async Task UndoAsync(HttpClient client, string id)
    {
        var preview = await client.PostAsync($"/api/DataExport/safety-copies/{id}/preview", null);
        Assert.True(preview.IsSuccessStatusCode, await preview.Content.ReadAsStringAsync());
        var summary = await preview.Content.ReadFromJsonAsync<JsonElement>();
        using var form = new MultipartFormDataContent { { new StringContent(summary.GetProperty("confirmation").GetString()!), "confirmation" } };
        var response = await client.PostAsync($"/api/DataExport/safety-copies/{id}/restore", form);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
    }
}
