using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;
using GamesDatabase.Api.Domain.Entities;
using GamesDatabase.Api.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.DependencyInjection;

namespace GamesDatabase.Api.Tests;

/// <summary>
/// An account with something in every table and every column, and a comparison that does not depend
/// on internal IDs. Columns are filled by reflection over the model, so a new one is covered by itself.
/// </summary>
internal static class FullBackupFixture
{
    public const string Source = "BackupSource";

    /// <summary>What a full copy deliberately leaves out, and why.</summary>
    public static readonly Dictionary<Type, string> Excluded = new()
    {
        [typeof(RefreshToken)] = "session",
        [typeof(HouseholdConnection)] = "household connection",
        [typeof(HouseholdAuthorizationCode)] = "household connection",
        [typeof(HouseholdAccessToken)] = "household connection",
        [typeof(HouseholdRefreshToken)] = "household connection",
        [typeof(CompanionAccount)] = "names the account for its connected PCs",
        [typeof(CompanionGrant)] = "device authorization and credential hashes",
        [typeof(GameExportCache)] = "cache",
        [typeof(GameViewExportCache)] = "cache",
        [typeof(SteamAppCache)] = "cache",
        [typeof(DailyGamePick)] = "cache",
        [typeof(MetadataAutofillJob)] = "running job",
        [typeof(NetworkSyncJob)] = "running job",
        [typeof(SteamWishlistAnalysisGate)] = "running job",
        [typeof(OnboardingState)] = "tutorial progress",
        [typeof(BackupSchedule)] = "server schedule",
    };

    public static readonly Type[] Included =
    [
        typeof(GamePlatform), typeof(GameStatus), typeof(GamePlayWith), typeof(GamePlayedStatus), typeof(GameReplayType),
        typeof(Game), typeof(GamePlayWithMapping), typeof(GameReplay), typeof(GameHistoryEntry), typeof(CompanionSession),
        typeof(PlaylistGroup), typeof(Playlist), typeof(PlaylistItem), typeof(GameView), typeof(CollectionPreferences),
        typeof(SteamAchievementSet), typeof(SteamAchievement), typeof(SteamWishlistItem), typeof(SteamWishlistPriceSnapshot), typeof(SteamWishlistAnalysisJob), typeof(SteamReplay),
        typeof(DuplicateGameDismissal), typeof(SteamMatchDismissal), typeof(SteamGridDbArtworkDismissal), typeof(User),
    ];

    private static readonly string[] Bookkeeping = ["Id", "UserId", "ModifiedSinceExport", "CreationRequestId", "CreationRequestHash"];
    // Account identity never travels; these JSON columns hold IDs and are compared by name below.
    private static readonly string[] Identity = ["Username", "Email", "PasswordHash", "Role", "IsDefault", "CreatedAt", "UpdatedAt"];
    public const string Photo = "data:image/png;base64,iVBORw0KGgo=";
    private static readonly string[] IdJson = ["RulesJson", "FiltersJson", "HomeConfigJson", "GotySelectionsJson"];

    public static async Task<HttpClient> ClientAsync(GamesDatabaseApiFactory factory, string username)
    {
        await factory.EnsureSeededAsync();
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<GamesDbContext>();
            if (!await db.Users.AnyAsync(user => user.Username == username))
            {
                db.Users.Add(new User { Username = username, Role = UserRole.Standard });
                await db.SaveChangesAsync();
            }
        }
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await factory.CreateWebTokenAsync(username));
        return client;
    }

    public static async Task<T> WithUserAsync<T>(GamesDatabaseApiFactory factory, string username, Func<GamesDbContext, int, Task<T>> action)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<GamesDbContext>();
        return await action(db, (await db.Users.SingleAsync(user => user.Username == username)).Id);
    }

    public static Task<int> FillAsync(GamesDatabaseApiFactory factory, string username) => WithUserAsync(factory, username, async (db, userId) =>
    {
        var seed = 0;
        T New<T>(Action<T>? fix = null) where T : class, new()
        {
            var item = new T();
            Fill(db.Model.FindEntityType(typeof(T))!, item, ++seed);
            typeof(T).GetProperty("UserId")?.SetValue(item, userId);
            fix?.Invoke(item);
            db.Set<T>().Add(item);
            return item;
        }
        var stamp = new DateTime(2025, 3, 4, 5, 6, 7, DateTimeKind.Utc);

        var platform = New<GamePlatform>(x => { x.Name = "PC, \"Deck\"; test"; x.Logo = null; x.IsActive = false; });
        var status = New<GameStatus>(x => { x.Name = "Doing"; x.IsDefault = true; x.StatusType = SpecialStatusType.NotFulfilled; x.IsActive = false; });
        var other = New<GameStatus>(x => { x.Name = "Done"; x.IsDefault = false; x.StatusType = SpecialStatusType.None; });
        var friend = New<GamePlayWith>(x => x.Name = "Smith, John");
        var solo = New<GamePlayWith>(x => x.Name = "Solo");
        var played = New<GamePlayedStatus>(x => x.Name = "Beaten");
        var type = New<GameReplayType>(x => { x.Name = "New Game+"; x.IsDefault = true; x.ReplayType = SpecialReplayType.Replay; });
        await db.SaveChangesAsync();

        Game Twin(string name, int? appId, Action<Game>? fix = null) => New<Game>(x =>
        {
            x.Name = name; x.SteamAppId = appId; x.StatusId = status.Id; x.PlatformId = platform.Id; x.PlayedStatusId = played.Id;
            x.Comment = "line one\nline \"two\", ünicode 日本; =SUM(A1)"; x.SampleBatchId = null; fix?.Invoke(x);
        });
        var first = Twin("Twin", null);
        var second = Twin("Twin", 3195580, x => x.StatusId = other.Id);
        var bare = New<Game>(x =>
        {
            x.Name = "Bare"; x.StatusId = other.Id; x.PlatformId = null; x.PlayedStatusId = null; x.SteamAppId = null;
            x.Comment = null; x.Released = null; x.Started = ""; x.Grade = null; x.IsCheaperByKey = null;
            x.Favorite = false; x.SampleBatchId = null; x.Developer = null; x.Logo = null;
        });
        await db.SaveChangesAsync();
        db.GamePlayWithMappings.AddRange(new GamePlayWithMapping { GameId = first.Id, PlayWithId = friend.Id }, new GamePlayWithMapping { GameId = second.Id, PlayWithId = solo.Id });
        foreach (var game in new[] { first, second })
        {
            // Two replays without a start date: nothing but their content tells them apart.
            New<GameReplay>(x => { x.GameId = game.Id; x.ReplayTypeId = type.Id; x.Started = null; x.Notes = "of " + game.Id % 2; });
            New<GameReplay>(x => { x.GameId = game.Id; x.ReplayTypeId = type.Id; });
            New<GameHistoryEntry>(x => { x.GameId = game.Id; x.GameName = game.Name; });
        }
        New<GameHistoryEntry>(x => { x.GameId = null; x.GameName = "Deleted long ago"; });
        New<CompanionSession>(x => { x.SessionId = Guid.Parse("00000000-0000-4000-8000-000000000001"); x.GameId = first.Id; x.Source = "steam"; x.SourceGameId = "1"; x.Name = "Linked"; x.StartUnixSeconds = 1000; x.EndUnixSeconds = 1100; x.DurationSeconds = 100; });
        New<CompanionSession>(x => { x.SessionId = Guid.Parse("00000000-0000-4000-8000-000000000002"); x.GameId = null; x.Source = "steam"; x.SourceGameId = "2"; x.Name = null; x.StartUnixSeconds = 1200; x.EndUnixSeconds = 1300; x.DurationSeconds = 100; });
        New<CompanionSession>(x => { x.SessionId = Guid.Parse("00000000-0000-4000-8000-000000000003"); x.GameId = null; x.Source = "steam"; x.SourceGameId = "3"; x.Name = "Open"; x.StartUnixSeconds = 1400; x.EndUnixSeconds = null; x.DurationSeconds = 0; });
        var folder = New<PlaylistGroup>(x => x.Name = "Folder");
        await db.SaveChangesAsync();

        var manual = New<Playlist>(x => { x.Name = "Manual"; x.GroupId = folder.Id; x.RulesJson = null; x.IsAutomatic = false; x.SampleBatchId = null; });
        var automatic = New<Playlist>(x =>
        {
            x.Name = "Automatic"; x.GroupId = null; x.IsAutomatic = true; x.SampleBatchId = null;
            x.RulesJson = JsonSerializer.Serialize(new { StatusIds = new[] { other.Id }, PlatformIds = new[] { platform.Id }, PlayedStatusIds = new[] { played.Id }, StatusPriorityIds = new[] { status.Id }, OrderedGameIds = new[] { second.Id }, ExcludedGameIds = new[] { first.Id }, SortBy = "Position", Future = "kept" });
        });
        // Only a view that no playlist can express is still stored: a filter on the comment is one.
        New<GameView>(x =>
        {
            x.Name = "View"; x.PlaylistCreatedAt = null; x.IsPublic = false; x.PinnedSlot = null; x.SortingJson = "[{\"Field\":\"Name\",\"Direction\":\"Ascending\",\"Order\":1}]";
            x.FiltersJson = JsonSerializer.Serialize(new ViewConfiguration { FilterGroups = [new FilterGroup { Filters = [new ViewFilter { Field = FilterField.Comment, Operator = FilterOperator.Contains, Value = "x" }, new ViewFilter { Field = FilterField.StatusId, Operator = FilterOperator.Equals, Value = other.Id }, new ViewFilter { Field = FilterField.PlatformId, Operator = FilterOperator.In, Value = new[] { platform.Id } }] }] });
        });
        New<GameView>(x => { x.Name = "Pinned"; x.PlaylistCreatedAt = null; x.IsPublic = true; x.PinnedSlot = 2; x.FiltersJson = "[{\"Field\":\"Comment\",\"Operator\":\"Contains\",\"Value\":\"y\"}]"; x.SortingJson = null; });
        await db.SaveChangesAsync();
        db.PlaylistItems.AddRange(new PlaylistItem { PlaylistId = manual.Id, GameId = second.Id, Position = 0 }, new PlaylistItem { PlaylistId = manual.Id, GameId = first.Id, Position = 1 });
        New<CollectionPreferences>(x =>
        {
            x.HomeConfigJson = JsonSerializer.Serialize(new
            {
                version = 1,
                revision = 0,
                rows = new object[] {
                new { id = "a", enabled = true, source = new { kind = "playlist", playlistId = automatic.Id }, presentation = "covers", previewCount = 12 },
                new { id = "b", enabled = true, source = new { kind = "playlist", playlistId = manual.Id }, presentation = "covers", previewCount = 12 } }
            });
            x.GotySelectionsJson = $"{{\"2025\":{second.Id}}}";
        });
        New<SteamAchievementSet>(x => { x.GameId = second.Id; x.SteamAppId = 3195580; x.GroupId = 1; x.IsPublic = false; x.IsActive = false; });
        New<SteamAchievement>(x => { x.GameId = second.Id; x.SteamAppId = 3195580; x.ApiName = "ACH_1"; x.IsActive = false; });
        New<SteamAchievement>(x => { x.GameId = null; x.SteamAppId = 10; x.ApiName = "ACH_2"; });
        New<SteamWishlistItem>(x =>
        {
            x.SteamAppId = 400;
            x.DecisionJson = """{"action":"wait","country":"ES","futureDecision":{"value":42}}""";
        });
        New<SteamReplay>(x => { x.Year = 2026; x.DataJson = "{\"seconds\":3600}"; });
        New<SteamWishlistPriceSnapshot>(x => { x.SteamAppId = 400; x.Status = "ok"; x.DiscountPercent = 25; });
        foreach (var (state, key) in new[] { ("manual", "manual:400:akp"), ("completed", "import") })
            New<SteamWishlistAnalysisJob>(x =>
            {
                x.State = state; x.RequestHash = key; x.Country = "ES"; x.ClientRequestId = Guid.NewGuid();
                x.ItemsJson = """[{"appId":400,"name":"Wished","sources":{"old-source":{"status":"ok","futureObservation":{"value":42}}}}]""";
                x.ActiveUserId = null; x.LeaseOwner = null; x.LeaseUntil = null; x.NextAttemptAt = null; x.CancelRequested = false;
            });
        New<DuplicateGameDismissal>(x => { x.GameIdA = first.Id; x.GameIdB = second.Id; });
        New<SteamMatchDismissal>(x => { x.GameId = bare.Id; x.SteamAppId = 55; });
        New<SteamGridDbArtworkDismissal>(x => { x.SteamGridDbId = 7; x.Role = "hero"; x.AssetId = 9; });
        var account = await db.Users.SingleAsync(user => user.Id == userId);
        Fill(db.Model.FindEntityType(typeof(User))!, account, ++seed, Identity);
        account.AvatarUrl = Photo;
        await db.SaveChangesAsync();
        // The context stamps new rows with "now"; give them old, distinct dates like real data.
        foreach (var entry in db.ChangeTracker.Entries().ToList())
            foreach (var property in entry.Properties.Where(p => p.Metadata.Name is "CreatedAt" or "UpdatedAt" && entry.Entity is Game or Playlist or GameView or GameReplay))
                await db.Database.ExecuteSqlRawAsync($"UPDATE \"{entry.Metadata.GetTableName()}\" SET \"{property.Metadata.GetColumnName()}\" = {{0}} WHERE rowid = {{1}}", stamp.AddMinutes(seed++), (int)entry.Property("Id").CurrentValue!);
        return 0;
    });

    private static void Fill(IEntityType type, object item, int seed, string[]? skip = null)
    {
        foreach (var property in type.GetProperties())
        {
            if (property.PropertyInfo is not { CanWrite: true } info || property.IsPrimaryKey() && property.Name == "Id" || property.IsForeignKey() || Bookkeeping.Contains(property.Name) || skip?.Contains(property.Name) == true) continue;
            var clr = Nullable.GetUnderlyingType(info.PropertyType) ?? info.PropertyType;
            object? value =
                clr == typeof(string) ? $"{property.Name}-{seed}" :
                clr == typeof(int) ? seed + 10 :
                clr == typeof(long) ? (long)seed + 1000 :
                clr == typeof(double) ? seed + 0.5 :
                clr == typeof(decimal) ? seed + 0.25m :
                clr == typeof(bool) ? true :
                clr == typeof(DateTime) ? new DateTime(2025, 1, 2, 3, 4, 5, DateTimeKind.Utc).AddMinutes(seed) :
                null;
            if (value is not null) info.SetValue(item, value);
        }
    }

    /// <summary>Every included row of one account as text, with references written as names.</summary>
    public static Task<List<string>> DescribeAsync(GamesDatabaseApiFactory factory, string username) => WithUserAsync(factory, username, async (db, userId) =>
    {
        var labels = new Dictionary<(Type, int), string>();
        var lines = new List<string>();
        foreach (var type in Included)
        {
            var entity = db.Model.FindEntityType(type)!;
            foreach (var item in await RowsAsync(db, type, userId))
            {
                var fields = new List<string>();
                foreach (var property in entity.GetProperties().OrderBy(p => p.Name, StringComparer.Ordinal))
                {
                    var name = property.Name;
                    if (Bookkeeping.Contains(name) || IdJson.Contains(name) || type == typeof(User) && Identity.Contains(name)
                        || type == typeof(CollectionPreferences) && name is "Revision" or "UpdatedAt") continue;
                    var value = property.PropertyInfo!.GetValue(item);
                    var parent = property.GetContainingForeignKeys().FirstOrDefault()?.PrincipalEntityType.ClrType;
                    if (parent == typeof(User)) continue;
                    if (parent is not null && value is int id) value = labels[(parent, id)];
                    fields.Add($"{name}={Text(value)}");
                }
                if (type == typeof(Playlist)) fields.Add("Rules=" + Named((string?)type.GetProperty("RulesJson")!.GetValue(item), labels));
                if (type == typeof(GameView)) fields.Add("Filters=" + Named((string?)type.GetProperty("FiltersJson")!.GetValue(item), labels));
                if (item is CollectionPreferences preferences)
                    fields.Add($"Home={Named(preferences.HomeConfigJson, labels)} Goty={Named(preferences.GotySelectionsJson, labels, typeof(Game))}");
                var line = $"{type.Name}: {string.Join(" | ", fields)}";
                lines.Add(line);
                if (type.GetProperty("Id") is { } key && key.GetValue(item) is int own)
                    labels[(type, own)] = $"<{type.Name} {type.GetProperty("Name")?.GetValue(item) ?? type.GetProperty("GameName")?.GetValue(item)} {type.GetProperty("SteamAppId")?.GetValue(item)}>";
            }
        }
        lines.Sort(StringComparer.Ordinal);
        return lines;
    });

    private static async Task<List<object>> RowsAsync(GamesDbContext db, Type type, int userId)
    {
        if (type == typeof(User)) return [await db.Users.AsNoTracking().SingleAsync(u => u.Id == userId)];
        if (type == typeof(GamePlayWithMapping)) return [.. await db.GamePlayWithMappings.AsNoTracking().Where(m => m.Game.UserId == userId).ToListAsync()];
        if (type == typeof(PlaylistItem)) return [.. await db.PlaylistItems.AsNoTracking().Where(i => i.Playlist.UserId == userId).ToListAsync()];
        var method = typeof(FullBackupFixture).GetMethod(nameof(OwnedAsync), System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.MakeGenericMethod(type);
        return await (Task<List<object>>)method.Invoke(null, [db, userId])!;
    }

    private static async Task<List<object>> OwnedAsync<T>(GamesDbContext db, int userId) where T : class =>
        [.. await db.Set<T>().AsNoTracking().Where(item => EF.Property<int>(item, "UserId") == userId).ToListAsync()];

    private static string Text(object? value) => value switch
    {
        null => "null",
        DateTime date => date.ToString("yyyy-MM-ddTHH:mm:ss.fffffff", CultureInfo.InvariantCulture),
        IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString()!,
    };

    /// <summary>Replaces every internal ID inside a JSON column with the name it points to.</summary>
    private static string Named(string? json, Dictionary<(Type, int), string> labels, Type? values = null)
    {
        if (json is null) return "null";
        var root = JsonNode.Parse(json);
        JsonNode? Label(Type type, JsonNode? node) => node is JsonValue value && value.TryGetValue<int>(out var id) ? labels.GetValueOrDefault((type, id), "dangling") : node?.DeepClone();
        void Walk(JsonNode? node, Type? direct)
        {
            if (node is JsonArray array) { foreach (var child in array) Walk(child, null); return; }
            if (node is not JsonObject obj) return;
            var field = (obj["Field"] ?? obj["field"])?.ToString();
            foreach (var (key, child) in obj.ToList())
            {
                var lower = key.ToLowerInvariant();
                Type? type = lower switch
                {
                    "statusids" or "statuspriorityids" or "includedstatusids" or "excludedstatusids" => typeof(GameStatus),
                    "platformids" => typeof(GamePlatform),
                    "playedstatusids" => typeof(GamePlayedStatus),
                    "orderedgameids" or "excludedgameids" => typeof(Game),
                    "playlistid" => typeof(Playlist),
                    "viewid" => typeof(GameView),
                    "value" or "secondvalue" => field switch { "StatusId" or "1" => typeof(GameStatus), "PlatformId" or "2" => typeof(GamePlatform), _ => null },
                    _ => direct,
                };
                if (type is null) { Walk(child, null); continue; }
                obj[key] = child is JsonArray list ? new JsonArray([.. list.Select(item => Label(type, item))]) : Label(type, child);
            }
        }
        Walk(root, values);
        return root!.ToJsonString();
    }
}
