using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using GamesDatabase.Api.Application.Interfaces;
using GamesDatabase.Api.Application.Services;
using GamesDatabase.Api.Common;
using GamesDatabase.Api.Configuration;
using GamesDatabase.Api.Contracts;
using GamesDatabase.Api.Domain.Entities;
using GamesDatabase.Api.Infrastructure.Persistence;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using SkiaSharp;
using Xunit;

namespace GamesDatabase.Api.Tests;

/// <summary>Real Program/JWT/CSV/SQLite and owned filesystem backup. Only external media is a fixture.</summary>
public sealed class OwnedBackupAccessTests(GamesDatabaseApiFactory factory) : IClassFixture<GamesDatabaseApiFactory>
{
    private sealed class Transport(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => send(request, token);
    }
    private sealed class Fixture : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "gdb-owned-backup-" + Guid.NewGuid().ToString("N"));
        public WebApplicationFactory<Program> Host { get; set; } = null!;
        public TaskCompletionSource? MediaEntered { get; set; }
        public TaskCompletionSource? ContinueMedia { get; set; }
        public int MediaRequests { get; set; }
        public void Dispose() { Host.Dispose(); if (Directory.Exists(Root)) Directory.Delete(Root, true); }
    }
    private Fixture Host(bool mediaFixture = true)
    {
        var fixture = new Fixture(); Directory.CreateDirectory(fixture.Root);
        fixture.Host = factory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["NetworkSync:Enabled"] = "true",
                ["NetworkSync:NetworkPath"] = fixture.Root
            }));
            builder.ConfigureTestServices(services =>
            {
                services.PostConfigure<NetworkSyncOptions>(options => { options.Enabled = true; options.NetworkPath = fixture.Root; });
                if (mediaFixture) services.AddHttpClient(ExportMediaHttpClient.Name).ConfigurePrimaryHttpMessageHandler(() => new Transport(async (request, token) =>
                {
                    fixture.MediaRequests++;
                    fixture.MediaEntered?.TrySetResult();
                    if (fixture.ContinueMedia is not null) await fixture.ContinueMedia.Task.WaitAsync(token);
                    Assert.Equal("images.backup-fixture.invalid", request.RequestUri!.Host); Assert.Null(request.Headers.Authorization); Assert.False(request.Headers.Contains("Cookie"));
                    using var bitmap = new SKBitmap(32, 32); bitmap.Erase(request.RequestUri.AbsolutePath.Contains("other-edition", StringComparison.Ordinal) ? SKColors.Orange : SKColors.CadetBlue); using var image = SKImage.FromBitmap(bitmap); using var data = image.Encode(SKEncodedImageFormat.Png, 100);
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(data.ToArray()) { Headers = { ContentType = new MediaTypeHeaderValue("image/png") } } };
                }));
            });
        });
        return fixture;
    }
    private sealed record Owner(HttpClient Client, int Id, int GameId, int PlaylistId, string Name);
    private static async Task<Owner> Seed(Fixture fixture, string label)
    {
        using var scope = fixture.Host.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<GamesDbContext>();
        var name = label + Guid.NewGuid().ToString("N"); var user = new User { Username = name, Role = UserRole.Standard }; db.Users.Add(user); await db.SaveChangesAsync();
        var status = new GameStatus { UserId = user.Id, Name = name + " backlog" }; db.GameStatuses.Add(status); await db.SaveChangesAsync();
        var game = new Game { UserId = user.Id, StatusId = status.Id, Name = name, Comment = label + "_PRIVATE_NOTE", Grade = 87, ManualPlaytimeMinutes = 125, Critic = 77, CriticProvider = "OpenCritic", Logo = "https://images.backup-fixture.invalid/logo.png", Hero = "https://images.backup-fixture.invalid/hero.png", Cover = "https://images.backup-fixture.invalid/cover.png" };
        var playlist = new Playlist { UserId = user.Id, Name = name + " list", HeroUrl = "https://images.backup-fixture.invalid/playlist.png" }; db.AddRange(game, playlist); await db.SaveChangesAsync();
        var client = fixture.Host.CreateClient(); client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", scope.ServiceProvider.GetRequiredService<IAuthService>().GenerateToken(user));
        return new(client, user.Id, game.Id, playlist.Id, name);
    }
    private static string GamePath(Fixture fixture, Owner owner) => Path.Combine(fixture.Root, owner.Id.ToString(), "Games", owner.Name);
    private static Task<GameDto?> Game(Owner owner) => owner.Client.GetFromJsonAsync<GameDto>($"/api/games/{owner.GameId}");

    [Fact]
    public async Task Standard_owner_can_export_and_import_CSV_without_changing_or_exporting_another_account()
    {
        using var fixture = Host(); var owner = await Seed(fixture, "A"); var foreign = await Seed(fixture, "B"); var before = (await Game(foreign))!;
        var csv = await owner.Client.GetStringAsync("/api/DataExport/full"); Assert.Contains("A_PRIVATE_NOTE", csv); Assert.DoesNotContain("B_PRIVATE_NOTE", csv);
        using (var edited = new MultipartFormDataContent())
        {
            edited.Add(new StringContent(csv.Replace("A_PRIVATE_NOTE", "A_EDITED_NOTE", StringComparison.Ordinal)), "csvFile", "owned-backup.csv");
            Assert.Equal(HttpStatusCode.BadRequest, (await owner.Client.PostImportAsync("/api/DataExport/full", edited)).StatusCode); Assert.Equal("A_PRIVATE_NOTE", (await Game(owner))!.Comment);
        }
        using (var scope = fixture.Host.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<GamesDbContext>();
            (await db.Games.FindAsync(owner.GameId))!.Comment = "A_UPDATED_NOTE"; await db.SaveChangesAsync();
        }
        using var form = new MultipartFormDataContent(); form.Add(new StringContent(csv), "csvFile", "owned-backup.csv");
        (await owner.Client.PostImportAsync("/api/DataExport/full", form)).EnsureSuccessStatusCode(); Assert.Equal("A_PRIVATE_NOTE", (await Game(owner))!.Comment);
        var after = (await Game(foreign))!; Assert.Equal(before.Comment, after.Comment); Assert.Equal(before.UpdatedAt, after.UpdatedAt); Assert.Equal(before.Cover, after.Cover);
    }

    [Fact]
    public async Task Standard_owner_can_sync_full_and_incremental_backups_and_relink_own_images_only()
    {
        using var fixture = Host(); var owner = await Seed(fixture, "A"); var foreign = await Seed(fixture, "B"); var before = (await Game(foreign))!;
        owner.Client.DefaultRequestHeaders.Add("X-User-Id", foreign.Id.ToString());
        foreach (var full in new[] { true, false })
        {
            var response = await owner.Client.PostAsJsonAsync($"/api/export/sync-to-network?userId={foreign.Id}", new { fullExport = full }); response.EnsureSuccessStatusCode();
            using var result = JsonDocument.Parse(await response.Content.ReadAsStringAsync()); Assert.Equal(1, result.RootElement.GetProperty("stats").GetProperty("totalGames").GetInt32());
        }
        var backup = Directory.GetFiles(Path.Combine(fixture.Root, owner.Id.ToString(), "Backups"), "*.csv"); Assert.Equal(2, backup.Length);
        Assert.All(backup, file => { var csv = File.ReadAllText(file); Assert.Contains("A_PRIVATE_NOTE", csv); Assert.DoesNotContain("B_PRIVATE_NOTE", csv); });
        foreach (var role in new[] { "logo", "hero", "cover" }) Assert.True(File.Exists(Path.Combine(GamePath(fixture, owner), role + ".png")));
        Assert.False(Directory.Exists(Path.Combine(fixture.Root, foreign.Id.ToString())));
        (await owner.Client.PostAsync($"/api/DataExport/update-image-urls?imageBaseUrl=https%3A%2F%2Fbackup.example&userId={foreign.Id}", null)).EnsureSuccessStatusCode();
        var game = (await Game(owner))!; Assert.Equal($"https://backup.example/game-images/{owner.Id}/Games/{owner.Name}/logo.png", game.Logo);
        Assert.Equal(87, game.Grade); Assert.Equal(125, game.ManualPlaytimeMinutes); Assert.Equal("A_PRIVATE_NOTE", game.Comment); Assert.Equal("OpenCritic", game.CriticProvider);
        var after = (await Game(foreign))!; Assert.Equal(before.UpdatedAt, after.UpdatedAt); Assert.Equal(before.Logo, after.Logo); Assert.Equal(before.Comment, after.Comment);
    }

    [Fact]
    public async Task Backup_of_89_games_and_four_lists_preserves_same_title_editions_by_owned_ID()
    {
        using var fixture = Host(); var owner = await Seed(fixture, "DuplicateEdition"); var foreign = await Seed(fixture, "ForeignEdition"); var foreignBefore = (await Game(foreign))!;
        int duplicateId;
        using (var scope = fixture.Host.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<GamesDbContext>(); var original = await db.Games.SingleAsync(game => game.Id == owner.GameId);
            var additions = Enumerable.Range(1, 88).Select(index => new Game
            {
                UserId = owner.Id,
                StatusId = original.StatusId,
                Name = index == 88 ? owner.Name : $"{owner.Name}_{index:D2}",
                Comment = $"EDITION_{index}",
                Grade = index == 88 ? 42 : 75,
                ManualPlaytimeMinutes = index == 88 ? 246 : 60,
                Cover = index == 88 ? "https://images.backup-fixture.invalid/other-edition.png" : null
            }).ToArray();
            db.Games.AddRange(additions);
            var lists = Enumerable.Range(1, 3).Select(index => new Playlist { UserId = owner.Id, Name = $"{owner.Name}_list_{index}", SortOrder = index }).ToArray();
            db.Playlists.AddRange(lists); await db.SaveChangesAsync(); duplicateId = additions[^1].Id;
            db.PlaylistItems.AddRange(new PlaylistItem { PlaylistId = owner.PlaylistId, GameId = duplicateId, Position = 0 }, new PlaylistItem { PlaylistId = lists[0].Id, GameId = original.Id, Position = 0 }, new PlaylistItem { PlaylistId = lists[1].Id, GameId = additions[0].Id, Position = 0 }, new PlaylistItem { PlaylistId = lists[2].Id, GameId = duplicateId, Position = 0 });
            await db.SaveChangesAsync();
        }

        Directory.CreateDirectory(GamePath(fixture, owner));
        var legacySentinel = Path.Combine(GamePath(fixture, owner), "retained-legacy-backup.txt"); await File.WriteAllTextAsync(legacySentinel, "KEEP_OLD_BACKUP");

        foreach (var full in new[] { true, false })
        {
            var response = await owner.Client.PostAsJsonAsync("/api/export/sync-to-network", new { fullExport = full });
            var body = await response.Content.ReadAsStringAsync(); Assert.True(response.IsSuccessStatusCode, body);
            using var result = JsonDocument.Parse(body); var stats = result.RootElement.GetProperty("stats");
            Assert.Equal(89, stats.GetProperty("totalGames").GetInt32()); Assert.Equal(4, stats.GetProperty("totalPlaylists").GetInt32());
        }

        var root = Path.Combine(fixture.Root, owner.Id.ToString());
        var infoFiles = Directory.GetFiles(Path.Combine(root, "Games"), "info.json", SearchOption.AllDirectories); Assert.Equal(89, infoFiles.Length);
        var metadata = infoFiles.Select(file => JsonDocument.Parse(File.ReadAllText(file))).ToList();
        try
        {
            Assert.Equal(89, metadata.Select(info => info.RootElement.GetProperty("gameId").GetInt32()).Distinct().Count());
            var editions = metadata.Where(info => info.RootElement.GetProperty("name").GetString() == owner.Name).ToList(); Assert.Equal(2, editions.Count);
            Assert.Contains(editions, info => info.RootElement.GetProperty("gameId").GetInt32() == owner.GameId && info.RootElement.GetProperty("grade").GetString() == "87" && info.RootElement.GetProperty("comment").GetString() == "DuplicateEdition_PRIVATE_NOTE");
            Assert.Contains(editions, info => info.RootElement.GetProperty("gameId").GetInt32() == duplicateId && info.RootElement.GetProperty("grade").GetString() == "42" && info.RootElement.GetProperty("manualPlaytimeMinutes").GetString() == "246");
        }
        finally { metadata.ForEach(info => info.Dispose()); }
        using var settings = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(root, "Settings", "Playlists.json")));
        Assert.Equal(4, settings.RootElement.GetArrayLength());
        Assert.Equal(duplicateId, settings.RootElement.EnumerateArray().Single(list => list.GetProperty("id").GetInt32() == owner.PlaylistId).GetProperty("games")[0].GetProperty("gameId").GetInt32());
        Assert.Equal("KEEP_OLD_BACKUP", await File.ReadAllTextAsync(legacySentinel));
        using (var originalCover = SKBitmap.Decode(Path.Combine(root, "Games", owner.Name + $"__gdb_{owner.GameId}", "cover.png"))) Assert.Equal(SKColors.CadetBlue, originalCover.GetPixel(0, 0));
        using (var otherCover = SKBitmap.Decode(Path.Combine(root, "Games", owner.Name + $"__gdb_{duplicateId}", "cover.png"))) Assert.Equal(SKColors.Orange, otherCover.GetPixel(0, 0));
        using (var listCover = SKBitmap.Decode(Path.Combine(root, "Playlists", FolderNameHelper.MakeSafeFolderName(owner.Name + " list"), "cover.png"))) Assert.Equal(SKColors.Orange, listCover.GetPixel(0, 0));
        var analysis = await owner.Client.GetFromJsonAsync<JsonElement>("/api/DataExport/analyze-folders");
        Assert.Empty(analysis.GetProperty("missingGameFolders").EnumerateArray()); Assert.Empty(analysis.GetProperty("orphanFolders").EnumerateArray());
        (await owner.Client.PostAsync("/api/DataExport/update-image-urls?imageBaseUrl=https%3A%2F%2Fbackup.example", null)).EnsureSuccessStatusCode();
        Assert.Contains($"__gdb_{owner.GameId}/cover.png", (await Game(owner))!.Cover);
        var otherAfter = await owner.Client.GetFromJsonAsync<GameDto>($"/api/games/{duplicateId}"); Assert.Contains($"__gdb_{duplicateId}/cover.png", otherAfter!.Cover); Assert.Equal(42, otherAfter.Grade); Assert.Equal(246, otherAfter.ManualPlaytimeMinutes);
        Assert.False(Directory.Exists(Path.Combine(fixture.Root, foreign.Id.ToString())));
        var foreignAfter = (await Game(foreign))!; Assert.Equal(foreignBefore.Comment, foreignAfter.Comment); Assert.Equal(foreignBefore.UpdatedAt, foreignAfter.UpdatedAt); Assert.Equal(foreignBefore.Cover, foreignAfter.Cover);
    }

    [Theory]
    [InlineData("absolute")]
    [InlineData("root-relative")]
    [InlineData("relative")]
    public async Task Backup_recovers_owned_encoded_old_image_paths_without_HTTP_or_copying_another_account(string urlKind)
    {
        using var fixture = Host(); var owner = await Seed(fixture, "OldImage"); var foreign = await Seed(fixture, "ForeignImage");
        using var bitmap = new SKBitmap(32, 32); bitmap.Erase(SKColors.CadetBlue); using var image = SKImage.FromBitmap(bitmap); using var encoded = image.Encode(SKEncodedImageFormat.Png, 100); var bytes = encoded.ToArray();
        var oldFolder = Path.Combine(fixture.Root, owner.Id.ToString(), "Games", "Old art (2024)"); Directory.CreateDirectory(oldFolder);
        var source = Path.Combine(oldFolder, "cover image.png"); await File.WriteAllBytesAsync(source, bytes);
        var foreignFolder = Path.Combine(fixture.Root, foreign.Id.ToString(), "Games", "Private"); Directory.CreateDirectory(foreignFolder); var foreignFile = Path.Combine(foreignFolder, "hero.png"); await File.WriteAllBytesAsync(foreignFile, bytes);
        var path = $"game-images/{owner.Id}/Games/Old%20art%20%282024%29/cover%20image.png?v=2#preview";
        var coverUrl = urlKind == "absolute" ? "https://backup-fixture.invalid/" + path : urlKind == "root-relative" ? "/" + path : path;
        using (var scope = fixture.Host.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<GamesDbContext>(); var game = await db.Games.SingleAsync(game => game.Id == owner.GameId);
            game.Logo = null; game.Cover = coverUrl; game.Hero = $"https://backup-fixture.invalid/game-images/{foreign.Id}/Games/Private/hero.png";
            (await db.Playlists.SingleAsync(list => list.Id == owner.PlaylistId)).HeroUrl = null; await db.SaveChangesAsync();
        }
        var response = await owner.Client.PostAsJsonAsync("/api/export/sync-to-network", new { fullExport = true }); response.EnsureSuccessStatusCode();
        using var result = JsonDocument.Parse(await response.Content.ReadAsStringAsync()); Assert.Equal(1, result.RootElement.GetProperty("stats").GetProperty("imagesFailed").GetInt32());
        Assert.Equal(bytes, await File.ReadAllBytesAsync(Path.Combine(GamePath(fixture, owner), "cover.png"))); Assert.False(File.Exists(Path.Combine(GamePath(fixture, owner), "hero.png")));
        Assert.Equal(bytes, await File.ReadAllBytesAsync(source)); Assert.Equal(bytes, await File.ReadAllBytesAsync(foreignFile)); Assert.Equal(0, fixture.MediaRequests);
        Assert.Equal(coverUrl, (await Game(owner))!.Cover);
    }

    [Fact]
    public async Task Standard_owner_can_inspect_duplicates_and_folders_and_clear_only_their_own_cache()
    {
        using var fixture = Host(); var owner = await Seed(fixture, "A"); var foreign = await Seed(fixture, "B");
        Directory.CreateDirectory(Path.Combine(GamePath(fixture, owner), "..", "Own_orphan")); Directory.CreateDirectory(GamePath(fixture, foreign));
        var ownCache = Path.Combine(fixture.Root, "_proxy_cache", owner.Id.ToString()); var foreignCache = Path.Combine(fixture.Root, "_proxy_cache", foreign.Id.ToString()); Directory.CreateDirectory(ownCache); Directory.CreateDirectory(foreignCache);
        await File.WriteAllTextAsync(Path.Combine(ownCache, "own.webp"), "owned fixture"); await File.WriteAllTextAsync(Path.Combine(foreignCache, "foreign.webp"), "foreign fixture");
        var folders = await owner.Client.GetStringAsync($"/api/DataExport/analyze-folders?userId={foreign.Id}"); Assert.Contains("Own_orphan", folders); Assert.DoesNotContain(foreign.Name, folders);
        var duplicates = await owner.Client.GetStringAsync("/api/DataExport/analyze-duplicate-games"); Assert.DoesNotContain(foreign.Name, duplicates);
        (await owner.Client.PostAsync($"/api/DataExport/clear-image-cache?userId={foreign.Id}", null)).EnsureSuccessStatusCode();
        Assert.False(File.Exists(Path.Combine(ownCache, "own.webp"))); Assert.True(File.Exists(Path.Combine(foreignCache, "foreign.webp")));
        using var traversal = new HttpRequestMessage(HttpMethod.Delete, "/api/DataExport/orphan-folder") { Content = JsonContent.Create(new { folderName = $"../../{foreign.Id}/Games/{foreign.Name}" }) };
        Assert.Equal(HttpStatusCode.BadRequest, (await owner.Client.SendAsync(traversal)).StatusCode); Assert.True(Directory.Exists(GamePath(fixture, foreign)));
        using var own = new HttpRequestMessage(HttpMethod.Delete, "/api/DataExport/orphan-folder") { Content = JsonContent.Create(new { folderName = "Own_orphan" }) }; (await owner.Client.SendAsync(own)).EnsureSuccessStatusCode();
        Assert.False(Directory.Exists(Path.Combine(fixture.Root, owner.Id.ToString(), "Games", "Own_orphan")));
        Assert.Equal(HttpStatusCode.Forbidden, (await owner.Client.GetAsync("/api/BackupSchedule/admin/users")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await owner.Client.GetAsync("/api/users")).StatusCode);
    }

    [Fact]
    public async Task The_maintenance_command_copies_and_links_only_the_accounts_it_is_given()
    {
        using var fixture = Host(); var owner = await Seed(fixture, "Command"); var foreign = await Seed(fixture, "Untouched"); var before = (await Game(foreign))!;
        var output = new StringWriter();
        Assert.Equal(2, await ImageCopyCommand.RunAsync(fixture.Host.Services, "https://images.example/path", [owner.Id.ToString()], output));
        Assert.Equal(1, await ImageCopyCommand.RunAsync(fixture.Host.Services, "https://images.example", ["99999999"], output));
        Assert.Equal(0, await ImageCopyCommand.RunAsync(fixture.Host.Services, "https://images.example", [owner.Id.ToString()], output));
        Assert.StartsWith($"https://images.example/game-images/{owner.Id}/Games/", (await Game(owner))!.Logo);
        Assert.True(File.Exists(Path.Combine(GamePath(fixture, owner), "logo.png")));
        Assert.Equal(before.Logo, (await Game(foreign))!.Logo); Assert.False(Directory.Exists(GamePath(fixture, foreign)));
    }

    [Fact]
    public async Task Apps_that_preview_links_can_ask_for_the_shared_picture_before_downloading_it()
    {
        using var fixture = Host(); using var visitor = fixture.Host.CreateClient();
        using var bitmap = new SKBitmap(120, 63); bitmap.Erase(SKColors.CadetBlue);
        using var image = SKImage.FromBitmap(bitmap); using var data = image.Encode(SKEncodedImageFormat.Jpeg, 90); var bytes = data.ToArray();
        await File.WriteAllBytesAsync(Path.Combine(fixture.Root, "share-card.jpg"), bytes);
        using var head = await visitor.SendAsync(new HttpRequestMessage(HttpMethod.Head, "/game-images/share-card.jpg?original=true"));
        Assert.Equal(HttpStatusCode.OK, head.StatusCode);
        Assert.Equal("image/jpeg", head.Content.Headers.ContentType?.MediaType);
        Assert.Equal(bytes.Length, head.Content.Headers.ContentLength);
        Assert.Equal(bytes, await visitor.GetByteArrayAsync("/game-images/share-card.jpg?original=true"));
    }

    [Fact]
    public async Task Left_over_folders_are_compared_with_the_one_in_use_before_deleting_or_using_them()
    {
        using var fixture = Host(); var owner = await Seed(fixture, "Spare");
        var root = Path.Combine(fixture.Root, owner.Id.ToString(), "Games");
        byte[] Picture(SKColor color) { using var bitmap = new SKBitmap(16, 16); bitmap.Erase(color); using var image = SKImage.FromBitmap(bitmap); using var data = image.Encode(SKEncodedImageFormat.Png, 100); return data.ToArray(); }
        var note = $$"""{"gameId":{{owner.GameId}},"name":"Earlier name"}""";
        async Task Folder(string name, byte[]? cover, string? info = null, byte[]? extra = null)
        {
            Directory.CreateDirectory(Path.Combine(root, name));
            if (cover is not null) await File.WriteAllBytesAsync(Path.Combine(root, name, "cover.png"), cover);
            if (extra is not null) await File.WriteAllBytesAsync(Path.Combine(root, name, "extra.png"), extra);
            if (info is not null) await File.WriteAllTextAsync(Path.Combine(root, name, "info.json"), info);
        }
        string Address(string folder) => $"https://shown.example/game-images/{owner.Id}/Games/{folder}/cover.png";
        async Task Change(Action<Game, Playlist> change)
        {
            using var scope = fixture.Host.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<GamesDbContext>();
            change(await db.Games.SingleAsync(game => game.Id == owner.GameId), await db.Playlists.SingleAsync(list => list.Id == owner.PlaylistId));
            await db.SaveChangesAsync();
        }
        var used = Picture(SKColors.CadetBlue); var other = Picture(SKColors.Orange);
        await Folder(owner.Name, used);
        await Folder("Earlier_name", other, note);
        await Folder("Same_pictures", used, note);
        await Folder("Same_and_more", used, note, other);
        await Folder("Shown_elsewhere", other, note);
        await Folder("Nobody", other);
        await Folder("Nothing", null);
        // The game opens its picture from the repeated folder, as happens after deleting its twin.
        await Change((game, list) => { game.Cover = Address("Same_pictures"); game.Hero = game.Logo = null; list.HeroUrl = Address("Shown_elsewhere"); });
        async Task<List<FolderReviewDto>> Review()
        {
            var body = await owner.Client.GetFromJsonAsync<JsonElement>("/api/DataExport/analyze-folders");
            return body.GetProperty("folderReviews").Deserialize<List<FolderReviewDto>>(new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        }
        async Task<HttpStatusCode> Send(HttpMethod method, string path, string folder)
        {
            using var request = new HttpRequestMessage(method, "/api/DataExport/" + path) { Content = JsonContent.Create(new { folderName = folder }) };
            return (await owner.Client.SendAsync(request)).StatusCode;
        }

        var reviews = await Review();
        var mine = Assert.Single(reviews, review => review.OwnerId == owner.GameId);
        Assert.Equal(["Earlier_name", "Same_and_more", "Same_pictures"], mine.Folders.Select(folder => folder.FolderName));
        Assert.Equal([false, false, true], mine.Folders.Select(folder => folder.Repeated));
        Assert.Equal([true, true, false], mine.Folders.Select(folder => folder.CanUse));
        Assert.False(Assert.Single(mine.Folders[0].Images).Same); Assert.True(Assert.Single(mine.Folders[2].Images).Same);
        Assert.StartsWith($"/game-images/{owner.Id}/Games/Same_pictures/cover.png?v=", Assert.Single(mine.Current).Url);
        Assert.Equal("Earlier name", mine.Folders[0].SavedName);
        Assert.DoesNotContain(reviews, review => review.Folders.Any(folder => folder.FolderName == "Shown_elsewhere"));
        var nobody = Assert.Single(reviews, review => review.Name == "Nobody"); Assert.Null(nobody.OwnerId); Assert.False(nobody.Folders[0].Repeated);
        Assert.True(Assert.Single(reviews, review => review.Name == "Nothing").Folders[0].Repeated);

        Assert.Equal(HttpStatusCode.Conflict, await Send(HttpMethod.Delete, "orphan-folder", owner.Name));
        Assert.Equal(HttpStatusCode.Conflict, await Send(HttpMethod.Delete, "orphan-folder", "Shown_elsewhere"));
        Assert.Equal(HttpStatusCode.NotFound, await Send(HttpMethod.Delete, "orphan-folder", "Not_there"));
        Assert.Equal(HttpStatusCode.Conflict, await Send(HttpMethod.Post, "folders/use-images", "Nobody"));

        // Deleting the repeated folder leaves the game showing the same picture from its own.
        var edited = (await Game(owner))!.UpdatedAt;
        Assert.Equal(HttpStatusCode.OK, await Send(HttpMethod.Delete, "orphan-folder", "Same_pictures"));
        Assert.Equal(Address(owner.Name), (await Game(owner))!.Cover); Assert.Equal(edited, (await Game(owner))!.UpdatedAt);
        Assert.False(Directory.Exists(Path.Combine(root, "Same_pictures")));

        // A picture that was never copied would be lost: it is not replaced.
        await Change((game, _) => game.Cover = "https://pictures.example/new.png");
        Assert.False(Assert.Single(await Review(), review => review.OwnerId == owner.GameId).Folders[0].CanUse);
        Assert.Equal(HttpStatusCode.Conflict, await Send(HttpMethod.Post, "folders/use-images", "Earlier_name"));
        await Change((game, _) => game.Cover = Address(owner.Name));

        Assert.Equal(HttpStatusCode.OK, await Send(HttpMethod.Post, "folders/use-images", "Earlier_name"));
        Assert.Equal(other, await File.ReadAllBytesAsync(Path.Combine(root, owner.Name, "cover.png")));
        Assert.Equal(used, await File.ReadAllBytesAsync(Path.Combine(root, "Earlier_name", "cover.png")));
        Assert.Equal(Address(owner.Name), (await Game(owner))!.Cover);

        Assert.Equal(HttpStatusCode.OK, await Send(HttpMethod.Delete, "orphan-folder", "Earlier_name"));
        Assert.Equal(HttpStatusCode.OK, await Send(HttpMethod.Delete, "orphan-folder", "Nobody"));
        Assert.True(File.Exists(Path.Combine(root, owner.Name, "cover.png")) && File.Exists(Path.Combine(root, "Shown_elsewhere", "cover.png")));
    }

    [Theory]
    [InlineData("javascript:alert(1)")]
    [InlineData("file:///private")]
    [InlineData("https://user:password@backup.example")]
    [InlineData("https://backup.example?redirect=http://127.0.0.1")]
    public async Task Image_relinking_rejects_unsafe_base_URLs_before_mutation(string url)
    {
        using var fixture = Host(); var owner = await Seed(fixture, "A"); var before = (await Game(owner))!;
        var response = await owner.Client.PostAsync("/api/DataExport/update-image-urls?imageBaseUrl=" + Uri.EscapeDataString(url), null); Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(before.Logo, (await Game(owner))!.Logo);
    }

    [Fact]
    public async Task Unavailable_storage_and_a_private_probe_target_preserve_saved_URLs_without_connecting()
    {
        using var fixture = Host(mediaFixture: false); var owner = await Seed(fixture, "A"); var before = (await Game(owner))!;
        var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0); listener.Start();
        try
        {
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var response = await owner.Client.PostAsync("/api/DataExport/update-image-urls?imageBaseUrl=" + Uri.EscapeDataString($"http://127.0.0.1:{port}"), null); response.EnsureSuccessStatusCode();
            Assert.False(listener.Pending()); Assert.Equal(before.Logo, (await Game(owner))!.Logo); Assert.DoesNotContain(fixture.Root, await response.Content.ReadAsStringAsync());
        }
        finally { listener.Stop(); }
    }

    [Fact]
    public async Task Changing_the_image_address_never_replaces_a_picture_chosen_later_nor_the_version_in_use()
    {
        using var fixture = Host(); var owner = await Seed(fixture, "Chosen");
        (await owner.Client.PostAsJsonAsync("/api/export/sync-to-network", new { fullExport = true })).EnsureSuccessStatusCode();
        // An older file with another extension is left in the folder.
        File.Copy(Path.Combine(GamePath(fixture, owner), "logo.png"), Path.Combine(GamePath(fixture, owner), "logo.jpg"));
        const string chosen = "https://art.fixture.invalid/new-hero.jpg";
        using (var scope = fixture.Host.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<GamesDbContext>(); var game = (await db.Games.FindAsync(owner.GameId))!;
            game.Hero = chosen; game.Logo = $"https://old.example/game-images/{owner.Id}/Games/{owner.Name}/logo.png"; await db.SaveChangesAsync();
        }
        foreach (var address in new[] { "https://one.example", "https://two.example" })
        {
            (await owner.Client.PostAsync("/api/DataExport/update-image-urls?imageBaseUrl=" + Uri.EscapeDataString(address), null)).EnsureSuccessStatusCode();
            var game = (await Game(owner))!;
            Assert.Equal(chosen, game.Hero);
            Assert.Equal($"{address}/game-images/{owner.Id}/Games/{owner.Name}/logo.png", game.Logo);
            Assert.Equal($"{address}/game-images/{owner.Id}/Games/{owner.Name}/cover.png", game.Cover);
        }
    }

    [Fact]
    public async Task Anonymous_requests_cannot_use_account_backup_tools()
    {
        using var fixture = Host(); using var client = fixture.Host.CreateClient();
        foreach (var path in new[] { "/api/DataExport/full", "/api/DataExport/analyze-folders", "/api/DataExport/analyze-duplicate-games" }) Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(path)).StatusCode);
        foreach (var path in new[] { "/api/DataExport/update-image-urls", "/api/DataExport/clear-image-cache" }) Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsync(path, null)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync("/api/export/sync-to-network", new { fullExport = true })).StatusCode);
    }

    [Fact]
    public async Task A_second_backup_for_the_same_account_is_rejected_without_writing_a_competing_backup()
    {
        using var fixture = Host(); var owner = await Seed(fixture, "A");
        fixture.MediaEntered = new(TaskCreationOptions.RunContinuationsAsynchronously); fixture.ContinueMedia = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var first = owner.Client.PostAsJsonAsync("/api/export/sync-to-network", new { fullExport = true }, cancellation.Token);
        try
        {
            await fixture.MediaEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var second = await owner.Client.PostAsJsonAsync("/api/export/sync-to-network", new { fullExport = true }, cancellation.Token);
            Assert.Equal(HttpStatusCode.Conflict, second.StatusCode); Assert.Contains("syncAlreadyRunning", await second.Content.ReadAsStringAsync());
        }
        finally { fixture.ContinueMedia.TrySetResult(); }
        (await first).EnsureSuccessStatusCode(); Assert.Single(Directory.GetFiles(Path.Combine(fixture.Root, owner.Id.ToString(), "Backups"), "*.csv"));
    }

    [Fact]
    public async Task An_authenticated_token_without_a_positive_owner_cannot_fall_back_to_another_account()
    {
        using var fixture = Host(); using var scope = fixture.Host.Services.CreateScope(); using var client = fixture.Host.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", scope.ServiceProvider.GetRequiredService<IAuthService>().GenerateToken(new User { Id = 0, Username = "Invalid-owner-fixture", Role = UserRole.Standard }));
        client.DefaultRequestHeaders.Add("X-User-Id", "1");
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsync("/api/DataExport/update-image-urls?imageBaseUrl=https%3A%2F%2Fbackup.example", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync("/api/export/sync-to-network", new { fullExport = true })).StatusCode);
    }
}
