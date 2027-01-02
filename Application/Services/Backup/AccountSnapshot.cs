using System.Text.Json;
using GamesDatabase.Api.Common;
using GamesDatabase.Api.Controllers;
using GamesDatabase.Api.Domain.Entities;
using GamesDatabase.Api.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;

namespace GamesDatabase.Api.Application.Services.Backup;

/// <summary>
/// The lossless part of a full CSV: one "Data" row per stored row of the account, with every column
/// taken from the database model, so a new column travels without touching this class.
/// </summary>
internal static class AccountSnapshot
{
    public const string RowType = "Data";

    /// <summary>Parents before children. A table missing here must be listed in <see cref="LeftOut"/>.</summary>
    public static readonly Type[] Tables =
    [
        typeof(User),
        typeof(GamePlatform), typeof(GameStatus), typeof(GamePlayWith), typeof(GamePlayedStatus), typeof(GameReplayType),
        typeof(Game), typeof(GamePlayWithMapping), typeof(GameReplay), typeof(GameHistoryEntry), typeof(CompanionSession),
        typeof(PlaylistGroup), typeof(Playlist), typeof(PlaylistItem), typeof(GameView), typeof(CollectionPreferences),
        typeof(SteamAchievementSet), typeof(SteamAchievement), typeof(SteamWishlistItem), typeof(SteamWishlistPriceSnapshot), typeof(SteamWishlistAnalysisJob), typeof(SteamReplay),
        typeof(DuplicateGameDismissal), typeof(SteamMatchDismissal), typeof(SteamGridDbArtworkDismissal),
    ];

    /// <summary>Credentials, sessions, caches, running jobs and settings of this server.</summary>
    public static readonly Type[] LeftOut =
    [
        typeof(RefreshToken), typeof(HouseholdConnection), typeof(HouseholdAuthorizationCode), typeof(HouseholdAccessToken),
        typeof(HouseholdRefreshToken), typeof(GameExportCache), typeof(GameViewExportCache), typeof(SteamAppCache),
        typeof(DailyGamePick), typeof(MetadataAutofillJob), typeof(NetworkSyncJob), typeof(SteamWishlistAnalysisGate),
        typeof(OnboardingState), typeof(BackupSchedule), typeof(CompanionAccount), typeof(CompanionGrant),
    ];

    // Only these travel for the account itself: never the name, password or role.
    private static readonly string[] AccountPreferences = [nameof(User.UseScoreColors), nameof(User.ScoreProvider), nameof(User.ShowPriceComparisonIcon), nameof(User.TutorialEnabled), nameof(User.PreferredLanguage), nameof(User.AvatarUrl)];
    private static readonly string[] AccountSteamLink = [nameof(User.SteamId), nameof(User.SteamNickname), nameof(User.SteamAvatarUrl), nameof(User.SteamLinkedAt)];

    // Manual wishlist decisions and analyses that are over. One still running stays on its server.
    private static readonly string[] SettledAnalyses = ["manual", "completed", "completedPartial", "cancelled"];
    private static readonly string[] RunningOnly = [nameof(SteamWishlistAnalysisJob.ActiveUserId), nameof(SteamWishlistAnalysisJob.LeaseOwner), nameof(SteamWishlistAnalysisJob.LeaseUntil), nameof(SteamWishlistAnalysisJob.NextAttemptAt), nameof(SteamWishlistAnalysisJob.CancelRequested)];

    internal static IEnumerable<IProperty> Columns(IEntityType entity) => entity.GetProperties().Where(property =>
        property.PropertyInfo is not null
        && property.Name is not ("UserId" or nameof(Game.ModifiedSinceExport) or nameof(Game.CreationRequestId) or nameof(Game.CreationRequestHash))
        && (entity.ClrType != typeof(SteamWishlistAnalysisJob) || !RunningOnly.Contains(property.Name))
        && (entity.ClrType != typeof(User) || property.Name == "Id" || AccountPreferences.Contains(property.Name) || AccountSteamLink.Contains(property.Name)));

    private static IEntityType? Parent(IProperty property) => property.GetContainingForeignKeys().FirstOrDefault()?.PrincipalEntityType;

    public static async Task<List<FullExportModel>> ExportAsync(GamesDbContext db, int userId, CancellationToken token, List<string>? omitted = null)
    {
        var rows = new List<FullExportModel>();
        var exported = new Dictionary<Type, HashSet<int>>();
        foreach (var table in Tables)
        {
            var entity = db.Model.FindEntityType(table)!;
            var ids = exported[table] = [];
            foreach (var item in await OwnedAsync(db, table, userId, tracked: false, token))
            {
                var values = new Dictionary<string, object?>();
                string? orphan = null;
                foreach (var property in Columns(entity))
                {
                    var value = property.PropertyInfo!.GetValue(item);
                    // A reference to a row that is not in the copy would make the copy unrestorable.
                    if (value is int id && Parent(property) is { } parent && parent.ClrType != typeof(User) && !exported[parent.ClrType].Contains(id))
                    {
                        if (property.IsNullable) value = null;
                        else orphan = $"{parent.ClrType.Name} #{id}";
                    }
                    values[property.Name] = value;
                }
                if (orphan is not null)
                {
                    omitted?.Add(Describe(table, values, orphan));
                    continue;
                }
                if (values.TryGetValue("Id", out var own) && own is int key) ids.Add(key);
                rows.Add(new() { Type = RowType, Name = table.Name, DataJson = JsonSerializer.Serialize(values) });
            }
        }
        return rows;
    }

    private static string Describe(Type table, Dictionary<string, object?> values, string missing)
    {
        var label = values.GetValueOrDefault("Name") ?? values.GetValueOrDefault("GameName");
        var id = values.TryGetValue("Id", out var own) ? $" #{own}" : "";
        return $"{table.Name}{id}{(label is null ? "" : $" \"{label}\"")}: refers to missing {missing}";
    }

    internal static Task<List<object>> OwnedAsync(GamesDbContext db, Type table, int userId, bool tracked, CancellationToken token)
    {
        if (table == typeof(User)) return ListAsync(db.Users.Where(user => user.Id == userId), tracked, token);
        if (table == typeof(GamePlayWithMapping)) return ListAsync(db.GamePlayWithMappings.Where(row => row.Game.UserId == userId).OrderBy(row => row.GameId).ThenBy(row => row.PlayWithId), tracked, token);
        if (table == typeof(PlaylistItem)) return ListAsync(db.PlaylistItems.Where(row => row.Playlist.UserId == userId).OrderBy(row => row.PlaylistId).ThenBy(row => row.Position).ThenBy(row => row.Id), tracked, token);
        if (table == typeof(CompanionSession)) return ListAsync(db.CompanionSessions.Where(row => row.UserId == userId).OrderBy(row => row.StartUnixSeconds).ThenBy(row => row.SessionId), tracked, token);
        if (table == typeof(SteamWishlistAnalysisJob)) return ListAsync(db.SteamWishlistAnalysisJobs.Where(job => job.UserId == userId && SettledAnalyses.Contains(job.State)).OrderBy(job => job.CreatedAt).ThenBy(job => job.Id), tracked, token);
        var method = typeof(AccountSnapshot).GetMethod(nameof(ByOwnerAsync), System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.MakeGenericMethod(table);
        return (Task<List<object>>)method.Invoke(null, [db, userId, tracked, token])!;
    }

    private static Task<List<object>> ByOwnerAsync<T>(GamesDbContext db, int userId, bool tracked, CancellationToken token) where T : class
    {
        IQueryable<T> query = db.Set<T>().Where(row => EF.Property<int>(row, "UserId") == userId);
        if (db.Model.FindEntityType(typeof(T))!.FindProperty("Id") is not null) query = query.OrderBy(row => EF.Property<object>(row, "Id"));
        return ListAsync(query, tracked, token);
    }

    private static async Task<List<object>> ListAsync<T>(IQueryable<T> query, bool tracked, CancellationToken token) where T : class =>
        [.. await (tracked ? query : query.AsNoTracking()).ToListAsync(token)];

    /// <summary>
    /// Writes the copy into one account. The caller owns the transaction: any exception must roll it back.
    /// Rows already there are updated, never duplicated; rows that are not in the copy are kept.
    /// </summary>
    public static async Task<SnapshotResult> RestoreAsync(GamesDbContext db, int userId, IReadOnlyList<FullExportModel> rows, CancellationToken token)
    {
        var result = new SnapshotResult();
        var maps = Tables.ToDictionary(table => table, _ => new Dictionary<int, int>());
        var byTable = rows.ToLookup(row => row.Name, StringComparer.Ordinal);
        var unknown = byTable.Select(group => group.Key).Except(Tables.Select(table => table.Name)).ToList();
        if (unknown.Count > 0) throw new ImportRejectedException($"The copy has data this version cannot restore: {string.Join(", ", unknown)}. Update the application first.");

        db.PreserveStoredValues = true;
        try
        {
            foreach (var table in Tables)
            {
                var entity = db.Model.FindEntityType(table)!;
                var columns = Columns(entity).ToList();
                var incoming = byTable[table.Name].Select(row => Read(row, columns)).ToList();
                var owned = await OwnedAsync(db, table, userId, tracked: true, token);

                // Links are replaced for every restored parent, so what was removed stays removed.
                if (table == typeof(GamePlayWithMapping) || table == typeof(PlaylistItem))
                {
                    var restored = table == typeof(PlaylistItem) ? maps[typeof(Playlist)].Values.ToHashSet() : maps[typeof(Game)].Values.ToHashSet();
                    var stale = owned.Where(item => restored.Contains(item is PlaylistItem link ? link.PlaylistId : ((GamePlayWithMapping)item).GameId)).ToList();
                    db.RemoveRange(stale);
                    await db.SaveChangesAsync(token);
                    owned = owned.Except(stale).ToList();
                }

                foreach (var values in incoming) Remap(columns, values, maps, table);
                if (table == typeof(User))
                {
                    foreach (var values in incoming)
                    {
                        // One Steam account signs into one user: never give it to a second one.
                        var steamId = values.GetValueOrDefault(nameof(User.SteamId)) as string;
                        var taken = !string.IsNullOrEmpty(steamId) && await db.Users.AnyAsync(user => user.Id != userId && user.SteamId == steamId, token);
                        if (taken) result.Warnings.Add("Steam link left out: that Steam account belongs to another user here");
                        RestoreAccount((User)owned.Single(), values, taken);
                    }
                    await db.SaveChangesAsync(token);
                    continue;
                }

                var targets = Match(table, incoming, owned);
                if (table == typeof(SteamWishlistAnalysisJob)) (incoming, targets) = await OnlyNewerAnalysesAsync(db, userId, incoming, targets, token);
                await MakeWayForNamesAsync(db, entity, incoming, owned, targets, token);
                var pins = table == typeof(GameView) ? owned.Cast<GameView>().Where(view => view.PinnedSlot is not null).ToDictionary(view => view.PinnedSlot!.Value) : null;
                var written = new List<(object Item, Dictionary<string, object?> Values, bool Added)>();
                for (var index = 0; index < incoming.Count; index++)
                {
                    var values = incoming[index];
                    var item = targets[index];
                    var added = item is null;
                    if (item is CompanionSession session && !MergeSession(session, values)) continue;
                    item ??= Activator.CreateInstance(table)!;
                    if (item is CollectionPreferences preferences)
                    {
                        values[nameof(CollectionPreferences.Revision)] = preferences.Revision + 1;
                        result.PreferencesRestored = true;
                    }
                    if (item is GameView view) KeepDestinationPins(view, values, pins!);
                    if (table == typeof(GamePlatform)) CheckLogo(values, result);
                    entity.FindProperty("UserId")?.PropertyInfo!.SetValue(item, userId);
                    Apply(columns, item, values);
                    if (item is Game game) game.ModifiedSinceExport = true;
                    if (added) db.Add(item);
                    written.Add((item, values, added));
                }
                await db.SaveChangesAsync(token);
                // A column with a database default ignores "false" or 0 on insert: write those again.
                foreach (var (item, values, added) in written.Where(row => row.Added)) Apply(columns, item, values);
                await db.SaveChangesAsync(token);

                foreach (var (item, values, added) in written)
                {
                    if (values.TryGetValue("Id", out var old) && old is int oldId) maps[table][oldId] = (int)entity.FindProperty("Id")!.PropertyInfo!.GetValue(item)!;
                    result.Count(table, added);
                }
                db.ChangeTracker.Clear();
            }
        }
        finally
        {
            db.PreserveStoredValues = false;
            db.ChangeTracker.Clear();
        }
        return result;
    }

    private static bool MergeSession(CompanionSession stored, Dictionary<string, object?> values)
    {
        if (!Equals(values.GetValueOrDefault(nameof(CompanionSession.Source)), stored.Source)
            || !Equals(values.GetValueOrDefault(nameof(CompanionSession.SourceGameId)), stored.SourceGameId)
            || !Equals(values.GetValueOrDefault(nameof(CompanionSession.StartUnixSeconds)), stored.StartUnixSeconds)) return false;
        var end = values.GetValueOrDefault(nameof(CompanionSession.EndUnixSeconds)) as long?;
        if (end is null || stored.EndUnixSeconds is not null && end <= stored.EndUnixSeconds)
        {
            values[nameof(CompanionSession.EndUnixSeconds)] = stored.EndUnixSeconds;
            values[nameof(CompanionSession.DurationSeconds)] = stored.DurationSeconds;
        }
        if (values.GetValueOrDefault(nameof(CompanionSession.Name)) is null) values[nameof(CompanionSession.Name)] = stored.Name;
        if (values.GetValueOrDefault(nameof(CompanionSession.GameId)) is null) values[nameof(CompanionSession.GameId)] = stored.GameId;
        return true;
    }

    /// <summary>
    /// Names are unique per account. A new installation has default catalogs, so a renamed special
    /// status can ask for a name another row holds: claimed rows step aside for a moment and a row
    /// that is not in the copy keeps its games under a suffixed name.
    /// </summary>
    private static async Task MakeWayForNamesAsync(GamesDbContext db, IEntityType entity, List<Dictionary<string, object?>> incoming, List<object> owned, object?[] targets, CancellationToken token)
    {
        if (entity.FindProperty("Name")?.PropertyInfo is not { } name
            || !entity.GetIndexes().Any(index => index.IsUnique && index.Properties.Select(p => p.Name).SequenceEqual(["UserId", "Name"]))) return;
        var wanted = incoming.Select(values => values.GetValueOrDefault("Name") as string ?? "").ToHashSet(StringComparer.Ordinal);
        var taken = owned.Select(item => (string)name.GetValue(item)!).Concat(wanted).ToHashSet(StringComparer.Ordinal);
        var claimed = new HashSet<object>(targets.OfType<object>(), ReferenceEqualityComparer.Instance);
        foreach (var item in owned.Where(item => !claimed.Contains(item) && wanted.Contains((string)name.GetValue(item)!)))
            name.SetValue(item, FreeName((string)name.GetValue(item)!, taken));
        for (var index = 0; index < targets.Length; index++)
            if (targets[index] is { } item && (string)name.GetValue(item)! != incoming[index].GetValueOrDefault("Name") as string)
                name.SetValue(item, Guid.NewGuid().ToString("N"));
        await db.SaveChangesAsync(token);
    }

    /// <summary>An analysis or decision already stored and as recent as the one in the copy is left as it is.</summary>
    private static async Task<(List<Dictionary<string, object?>>, object?[])> OnlyNewerAnalysesAsync(GamesDbContext db, int userId, List<Dictionary<string, object?>> incoming, object?[] targets, CancellationToken token)
    {
        // Includes the running ones, so their request is never written a second time.
        var requests = (await db.SteamWishlistAnalysisJobs.Where(job => job.UserId == userId).Select(job => job.ClientRequestId).ToListAsync(token)).ToHashSet();
        var keep = Enumerable.Range(0, incoming.Count).Where(index => targets[index] is SteamWishlistAnalysisJob stored
            ? incoming[index].GetValueOrDefault(nameof(SteamWishlistAnalysisJob.UpdatedAt)) is DateTime updated && updated > stored.UpdatedAt
            : incoming[index].GetValueOrDefault(nameof(SteamWishlistAnalysisJob.ClientRequestId)) is not Guid request || !requests.Contains(request)).ToList();
        return (keep.Select(index => incoming[index]).ToList(), keep.Select(index => targets[index]).ToArray());
    }

    public static string FreeName(string name, HashSet<string> taken)
    {
        for (var number = 2; ; number++)
            if (taken.Add($"{name} ({number})")) return $"{name} ({number})";
    }

    private static Dictionary<string, object?> Read(FullExportModel row, List<IProperty> columns)
    {
        Dictionary<string, JsonElement> stored;
        try { stored = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(row.DataJson ?? "null") ?? throw new JsonException(); }
        catch (JsonException) { throw new ImportRejectedException($"A {row.Name} row of the copy is not readable."); }
        var values = new Dictionary<string, object?>();
        foreach (var property in columns)
        {
            // A column added after the copy was made keeps its default.
            if (!stored.TryGetValue(property.Name, out var element)) continue;
            try { values[property.Name] = element.Deserialize(property.ClrType); }
            catch (JsonException) { throw new ImportRejectedException($"{row.Name}.{property.Name} has an invalid value."); }
        }
        return values;
    }

    private static void Apply(List<IProperty> columns, object item, Dictionary<string, object?> values)
    {
        foreach (var property in columns)
            if (property.Name != "Id" && values.TryGetValue(property.Name, out var value))
                property.PropertyInfo!.SetValue(item, value);
    }

    private static void Remap(List<IProperty> columns, Dictionary<string, object?> values, Dictionary<Type, Dictionary<int, int>> maps, Type table)
    {
        foreach (var property in columns)
        {
            if (Parent(property) is not { } parent || parent.ClrType == typeof(User) || values.GetValueOrDefault(property.Name) is not int old) continue;
            values[property.Name] = maps[parent.ClrType].TryGetValue(old, out var id) ? id
                : throw new ImportRejectedException($"The copy is incomplete: a {table.Name} row refers to a missing {parent.ClrType.Name}.");
        }
        if (table == typeof(DuplicateGameDismissal) && values[nameof(DuplicateGameDismissal.GameIdA)] is int a && values[nameof(DuplicateGameDismissal.GameIdB)] is int b && a > b)
            (values[nameof(DuplicateGameDismissal.GameIdA)], values[nameof(DuplicateGameDismissal.GameIdB)]) = (b, a);
        if (values.GetValueOrDefault(nameof(Playlist.RulesJson)) is string rules) values[nameof(Playlist.RulesJson)] = StoredReferences.Rules(rules, maps);
        if (values.GetValueOrDefault(nameof(GameView.FiltersJson)) is string filters) values[nameof(GameView.FiltersJson)] = StoredReferences.ViewFilters(filters, maps);
        if (values.GetValueOrDefault(nameof(CollectionPreferences.HomeConfigJson)) is string home) values[nameof(CollectionPreferences.HomeConfigJson)] = StoredReferences.Home(home, maps);
        if (values.GetValueOrDefault(nameof(CollectionPreferences.GotySelectionsJson)) is string goty) values[nameof(CollectionPreferences.GotySelectionsJson)] = StoredReferences.Goty(goty, maps);
    }

    private static void CheckLogo(Dictionary<string, object?> values, SnapshotResult result)
    {
        var logo = values.GetValueOrDefault(nameof(GamePlatform.Logo)) as string;
        if (PlatformLogoContent.Validate(logo) is null) return;
        values.Remove(nameof(GamePlatform.Logo));
        result.Warnings.Add($"Unsafe platform logo left out: {values.GetValueOrDefault(nameof(GamePlatform.Name))}");
    }

    private static void RestoreAccount(User account, Dictionary<string, object?> values, bool steamTaken)
    {
        // A Steam account already linked here wins over the one in the copy.
        var linked = steamTaken || !string.IsNullOrEmpty(account.SteamId);
        // A copy without a photo keeps the one stored here, and one that is not a real image is left out.
        if (values.GetValueOrDefault(nameof(User.AvatarUrl)) is not string photo || !UserAvatar.IsValid(photo)) values.Remove(nameof(User.AvatarUrl));
        foreach (var (name, value) in values)
            if (AccountPreferences.Contains(name) || !linked && AccountSteamLink.Contains(name))
                typeof(User).GetProperty(name)!.SetValue(account, value);
    }

    private static void KeepDestinationPins(GameView view, Dictionary<string, object?> values, Dictionary<int, GameView> pins)
    {
        var slot = values.GetValueOrDefault(nameof(GameView.PinnedSlot)) as int?;
        if (values.GetValueOrDefault(nameof(GameView.IsPublic)) is false) slot = null;
        else if (view.PinnedSlot is not null || slot is not null && pins.TryGetValue(slot.Value, out var holder) && holder != view) slot = view.PinnedSlot;
        if (slot is not null) pins[slot.Value] = view;
        values[nameof(GameView.PinnedSlot)] = slot;
        if (view.LastUsedAt is { } used && (values.GetValueOrDefault(nameof(GameView.LastUsedAt)) as DateTime? ?? default) < used) values[nameof(GameView.LastUsedAt)] = used;
    }

    /// <summary>The stored row each incoming row updates, or null for a new one. A stored row is claimed once.</summary>
    private static object?[] Match(Type table, List<Dictionary<string, object?>> incoming, List<object> owned)
    {
        if (table == typeof(Game))
        {
            var stored = owned.Cast<Game>().ToDictionary(game => game.Id);
            var matches = ImportGameMatcher.Match(
                incoming.Select(values => new ImportGameIdentity(values.GetValueOrDefault("Id") as int?, values.GetValueOrDefault("Name") as string ?? "", values.GetValueOrDefault("SteamAppId") as int?, values.GetValueOrDefault("PlatformId")?.ToString(), values.GetValueOrDefault("Released") as string)).ToList(),
                stored.Values.Select(game => new ImportGameIdentity(game.Id, game.Name, game.SteamAppId, game.PlatformId?.ToString(), game.Released)).ToList());
            return matches.Select(id => id is null ? null : (object)stored[id.Value]).ToArray();
        }

        var result = new object?[incoming.Count];
        var free = new HashSet<object>(owned, ReferenceEqualityComparer.Instance);
        // Each key is tried for every row before the next, weaker one.
        foreach (var key in Keys(table))
        {
            var candidates = new Dictionary<string, Queue<object>>(StringComparer.Ordinal);
            foreach (var item in owned.Where(free.Contains))
            {
                if (key(name => item.GetType().GetProperty(name)!.GetValue(item)) is not { } found) continue;
                if (!candidates.TryGetValue(found, out var queue)) candidates[found] = queue = new();
                queue.Enqueue(item);
            }
            for (var index = 0; index < incoming.Count; index++)
            {
                if (result[index] is not null) continue;
                var values = incoming[index];
                if (key(name => values.GetValueOrDefault(name)) is { } wanted && candidates.TryGetValue(wanted, out var queue) && queue.Count > 0)
                {
                    result[index] = queue.Dequeue();
                    free.Remove(result[index]!);
                }
            }
        }
        return result;
    }

    private static IEnumerable<Func<Func<string, object?>, string?>> Keys(Type table)
    {
        static Func<Func<string, object?>, string?> Of(params string[] names) => read => JsonSerializer.Serialize(names.Select(read));
        static Func<Func<string, object?>, string?> Folded(string name) => read => (read(name) as string)?.ToUpperInvariant();
        static Func<Func<string, object?>, string?> Special(string kind) => read => read("IsDefault") is true && Convert.ToInt32(read(kind) ?? 0) != 0 ? Convert.ToInt32(read(kind)).ToString() : null;

        if (table == typeof(GameStatus)) return [Special(nameof(GameStatus.StatusType)), Of("Name"), Folded("Name")];
        if (table == typeof(GameReplayType)) return [Special(nameof(GameReplayType.ReplayType)), Of("Name"), Folded("Name")];
        if (table == typeof(GameReplay)) return [Of("GameId", "ReplayTypeId", "CreatedAt"), Of("GameId", "ReplayTypeId", "Started", "Finished", "Grade", "Notes", "Released")];
        if (table == typeof(GameHistoryEntry)) return [Of("GameId", "GameName", "ActionType", "Field", "OldValue", "NewValue", "ChangedAt"), Of("GameName", "ActionType", "Field", "OldValue", "NewValue", "ChangedAt")];
        if (table == typeof(CompanionSession)) return [Of(nameof(CompanionSession.SessionId))];
        if (table == typeof(SteamAchievementSet)) return [Of("SteamAppId", "GroupId")];
        if (table == typeof(SteamAchievement)) return [Of("SteamAppId", "ApiName")];
        if (table == typeof(SteamReplay)) return [Of("Year")];
        if (table == typeof(SteamWishlistItem)) return [Of("SteamAppId")];
        if (table == typeof(SteamWishlistPriceSnapshot)) return [Of("SteamAppId", "Provider", "Country", "Status", "CheckedAt")];
        // One manual decision per game and source; analyses are known by the request that made them.
        if (table == typeof(SteamWishlistAnalysisJob)) return [read => read("State") is "manual" ? Of("Country", "RequestHash")(read) : null, Of("ClientRequestId")];
        if (table == typeof(DuplicateGameDismissal)) return [Of("GameIdA", "GameIdB")];
        if (table == typeof(SteamMatchDismissal)) return [Of("SteamAppId", "GameId")];
        if (table == typeof(SteamGridDbArtworkDismissal)) return [Of("SteamGridDbId", "Role", "AssetId")];
        if (table == typeof(GamePlayWithMapping)) return [Of("GameId", "PlayWithId")];
        if (table == typeof(PlaylistItem)) return [Of("PlaylistId", "GameId")];
        if (table == typeof(CollectionPreferences)) return [_ => "one"];
        return [Of("Name"), Folded("Name")];
    }
}

internal sealed class SnapshotResult
{
    private readonly Dictionary<Type, (int Imported, int Updated)> counts = [];
    public bool PreferencesRestored { get; set; }
    public List<string> Warnings { get; } = [];

    public void Count(Type table, bool added)
    {
        var (imported, updated) = counts.GetValueOrDefault(table);
        counts[table] = added ? (imported + 1, updated) : (imported, updated + 1);
    }

    public object Of<T>() => new { imported = counts.GetValueOrDefault(typeof(T)).Imported, updated = counts.GetValueOrDefault(typeof(T)).Updated };
}

public sealed class ImportRejectedException(params string[] errors) : Exception(errors.FirstOrDefault())
{
    public const string BadValue = "The file has a value that cannot be stored. Nothing was imported.";

    public IReadOnlyList<string> Errors { get; } = errors;

    /// <summary>A failure caused by what the file says, not by the server: a value or a broken constraint.</summary>
    public static bool IsBadData(Exception error) =>
        error is FormatException or OverflowException or ArgumentException or CsvHelper.CsvHelperException
        || error is DbUpdateException { InnerException: Microsoft.Data.Sqlite.SqliteException { SqliteErrorCode: 19 } };
}
