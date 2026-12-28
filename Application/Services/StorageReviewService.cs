using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using GamesDatabase.Api.Application.Services.Backup;
using GamesDatabase.Api.Common;
using GamesDatabase.Api.Configuration;
using GamesDatabase.Api.Contracts;
using GamesDatabase.Api.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace GamesDatabase.Api.Application.Services;

public enum StorageChange { Done, NotFound, InUse, NothingToUse }

/// <summary>
/// Finds the image folders that are left over, compares them with the one in use and lets the owner
/// take their pictures or delete them. A folder in use is only deleted when the same pictures stay in another.
/// </summary>
public sealed class StorageReviewService(GamesDbContext context, IOptions<NetworkSyncOptions> options)
{
    private static readonly string[] ImageTypes = ["cover", "hero", "logo"];
    private static readonly string[] Extensions = [".png", ".jpg", ".jpeg", ".gif", ".webp", ".bmp", ".ico"];
    private static readonly StringComparer Names = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private readonly string _root = options.Value.NetworkPath;

    private sealed record Owner(int Id, string Name, string?[] Images);

    public async Task<List<FolderReviewDto>> ReviewAsync(int userId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(_root)) return [];
        var reviews = new List<FolderReviewDto>();
        foreach (var entityType in new[] { "Game", "Playlist" }) reviews.AddRange(await ReviewAsync(userId, entityType, cancellationToken));
        return reviews;
    }

    /// <summary>
    /// Deletes a left over folder. Use is checked again now, not when it was listed. Addresses that still
    /// open pictures from it move first to the folder in use, only when that one has the very same files.
    /// </summary>
    public async Task<StorageChange> DeleteAsync(int userId, string entityType, string folderName, CancellationToken cancellationToken = default)
    {
        var path = Path.Combine(EntityRoot(userId, entityType), folderName);
        if (!Directory.Exists(path)) return StorageChange.NotFound;
        var folders = FolderNames(userId, entityType);
        var (owners, saves, shown) = await UsageAsync(userId, entityType, folders, cancellationToken);
        if (saves.Values.Contains(folderName, Names)) return StorageChange.InUse;
        if (shown.Contains(folderName))
        {
            var owner = OwnerOf(userId, entityType, folderName, ByWords(owners), SavedBy(saves));
            if (owner is not { } id || !await MoveAddressesAsync(userId, entityType, folderName, saves[id], cancellationToken)) return StorageChange.InUse;
        }
        DeleteDirectory(path);
        return StorageChange.Done;
    }

    /// <summary>
    /// Gives a game the pictures of one of its spare folders. The ones it had take their place in the
    /// spare folder, so nothing is lost and the same action undoes it.
    /// </summary>
    public async Task<StorageChange> UseImagesAsync(int userId, string entityType, string folderName, CancellationToken cancellationToken = default)
    {
        var root = EntityRoot(userId, entityType);
        if (!Directory.Exists(Path.Combine(root, folderName))) return StorageChange.NotFound;
        var (owners, saves, shown) = await UsageAsync(userId, entityType, FolderNames(userId, entityType), cancellationToken);
        if (saves.Values.Contains(folderName, Names) || shown.Contains(folderName)) return StorageChange.InUse;
        if (OwnerOf(userId, entityType, folderName, ByWords(owners), SavedBy(saves)) is not { } ownerId) return StorageChange.NothingToUse;
        var target = saves[ownerId];
        var current = owners.Single(owner => owner.Id == ownerId);
        var saved = await SavedTypesAsync(userId, entityType, current, target, cancellationToken);
        if (!CanUse(Path.Combine(root, folderName), saved)) return StorageChange.NothingToUse;

        var from = Path.Combine(root, folderName);
        var to = Path.Combine(root, target);
        Directory.CreateDirectory(to);
        var origin = current.Images.Select(ImageOrigin).FirstOrDefault(value => value is not null)
            ?? options.Value.ImageBaseUrl.TrimEnd('/');
        var chosen = new Dictionary<string, string>();
        foreach (var type in ImageTypes)
        {
            if (FindImage(from, type) is not { } next) continue;
            var previous = FindImage(to, type);
            var bytes = await File.ReadAllBytesAsync(next, cancellationToken);
            var replaced = previous is null ? null : await File.ReadAllBytesAsync(previous, cancellationToken);
            var written = Path.Combine(to, type + Path.GetExtension(next));
            // The old picture is safe in the spare folder before anything of the game changes.
            if (replaced is not null)
            {
                var kept = Path.Combine(from, type + Path.GetExtension(previous));
                await AtomicFile.WriteAsync(written, bytes);
                await AtomicFile.WriteAsync(kept, replaced);
                if (!Names.Equals(kept, next)) File.Delete(next);
                if (!Names.Equals(written, previous)) File.Delete(previous!);
            }
            else await AtomicFile.WriteAsync(written, bytes);
            chosen[type] = $"{origin}/game-images/{userId}/{Plural(entityType)}/{Uri.EscapeDataString(target)}/{Path.GetFileName(written)}";
        }
        if (entityType == "Playlist")
        {
            var playlist = await context.Playlists.SingleAsync(item => item.Id == ownerId && item.UserId == userId, cancellationToken);
            playlist.CoverUrl = chosen.GetValueOrDefault("cover", playlist.CoverUrl!);
            playlist.HeroUrl = chosen.GetValueOrDefault("hero", playlist.HeroUrl!);
            playlist.LogoUrl = chosen.GetValueOrDefault("logo", playlist.LogoUrl!);
        }
        else
        {
            var game = await context.Games.SingleAsync(item => item.Id == ownerId && item.UserId == userId, cancellationToken);
            game.Cover = chosen.GetValueOrDefault("cover", game.Cover!);
            game.Hero = chosen.GetValueOrDefault("hero", game.Hero!);
            game.Logo = chosen.GetValueOrDefault("logo", game.Logo!);
        }
        await context.SaveChangesAsync(cancellationToken);
        return StorageChange.Done;
    }

    private async Task<List<FolderReviewDto>> ReviewAsync(int userId, string entityType, CancellationToken cancellationToken)
    {
        var folders = FolderNames(userId, entityType);
        if (folders.Count == 0) return [];
        var (owners, saves, shown) = await UsageAsync(userId, entityType, folders, cancellationToken);
        var savedBy = SavedBy(saves);
        var byWords = ByWords(owners);
        var root = EntityRoot(userId, entityType);
        var groups = new Dictionary<string, (int? Owner, List<ReviewedFolderDto> Folders)>();
        foreach (var folder in folders.Where(folder => !savedBy.ContainsKey(folder)).Order(StringComparer.Ordinal))
        {
            var owner = OwnerOf(userId, entityType, folder, byWords, savedBy);
            var path = Path.Combine(root, folder);
            var main = owner is { } id ? Path.Combine(root, saves[id]) : null;
            var repeated = IsRepeated(path, main);
            // Used by something else and not repeated: there is nothing to decide about it.
            if (shown.Contains(folder) && !repeated) continue;
            var canUse = !repeated && owner is { } user && CanUse(path, await SavedTypesAsync(userId, entityType, owners.Single(item => item.Id == user), saves[user], cancellationToken));
            var files = Files(path);
            var key = owner is null ? "folder:" + Words(folder) : "owner:" + owner;
            if (!groups.TryGetValue(key, out var group)) groups[key] = group = (owner, []);
            group.Folders.Add(new ReviewedFolderDto(folder, repeated, canUse, Images(userId, entityType, folder, main),
                files.Sum(file => file.Length), files.Count, files.Count == 0 ? null : files.Max(file => file.LastWriteTimeUtc), ReadInfo(path, entityType).Name));
        }
        return [.. groups.Values.Select(group =>
        {
            if (group.Owner is not { } id) return new FolderReviewDto(entityType, group.Folders[0].SavedName ?? group.Folders[0].FolderName.Replace('_', ' '), null, [], group.Folders);
            var owner = owners.Single(item => item.Id == id);
            return new FolderReviewDto(entityType, owner.Name, id, Current(userId, entityType, owner, saves[id]), group.Folders);
        }).OrderBy(review => review.OwnerId is null).ThenBy(review => review.Name, StringComparer.CurrentCultureIgnoreCase)];
    }

    private static Dictionary<string, int> SavedBy(Dictionary<int, string> saves) => saves.ToDictionary(entry => entry.Value, entry => entry.Key, Names);
    private static ILookup<string, int> ByWords(List<Owner> owners) => owners.ToLookup(owner => Words(owner.Name), owner => owner.Id);

    /// <summary>A folder belongs with the one whose words match, or with the game it says it was saved for.</summary>
    private int? OwnerOf(int userId, string entityType, string folder, ILookup<string, int> byWords, Dictionary<string, int> savedBy)
    {
        var matches = byWords[Words(WithoutSuffix(folder))].Take(2).ToList();
        if (matches.Count == 1) return matches[0];
        return ReadInfo(Path.Combine(EntityRoot(userId, entityType), folder), entityType).Id is { } id && savedBy.ContainsValue(id) ? id : null;
    }

    /// <summary>Whether every file of the folder, apart from its note, is also in the one in use.</summary>
    private static bool IsRepeated(string folder, string? main)
    {
        var files = Files(folder).Where(file => !file.Name.Equals("info.json", StringComparison.OrdinalIgnoreCase)).ToList();
        if (files.Count == 0) return true;
        if (main is null || !Directory.Exists(main)) return false;
        var kept = Files(main);
        return files.All(file => kept.Any(other => SameFile(file, other)));
    }

    private static bool SameFile(FileInfo one, FileInfo other) =>
        one.Length == other.Length && File.ReadAllBytes(one.FullName).AsSpan().SequenceEqual(File.ReadAllBytes(other.FullName));

    /// <summary>The types whose current picture is safe in the folder in use, or that have none.</summary>
    private async Task<HashSet<string>> SavedTypesAsync(int userId, string entityType, Owner owner, string folder, CancellationToken cancellationToken)
    {
        var copied = entityType == "Game" ? await context.GameExportCaches.AsNoTracking().SingleOrDefaultAsync(item => item.GameId == owner.Id, cancellationToken) : null;
        var saved = new HashSet<string>();
        for (var index = 0; index < ImageTypes.Length; index++)
        {
            var address = owner.Images[index];
            var file = FindImage(Path.Combine(EntityRoot(userId, entityType), folder), ImageTypes[index]);
            var copy = index switch
            {
                0 => copied is { CoverDownloaded: true } ? copied.CoverUrl : null,
                1 => copied is { HeroDownloaded: true } ? copied.HeroUrl : null,
                _ => copied is { LogoDownloaded: true } ? copied.LogoUrl : null
            };
            if (string.IsNullOrWhiteSpace(address) || file is not null && (copy == address || LocalFile(userId, address) is { } shown && SameFile(shown, new FileInfo(file)))) saved.Add(ImageTypes[index]);
        }
        return saved;
    }

    private static bool CanUse(string folder, HashSet<string> saved)
    {
        var types = ImageTypes.Where(type => FindImage(folder, type) is not null).ToList();
        return types.Count > 0 && types.All(saved.Contains);
    }

    private FileInfo? LocalFile(int userId, string address)
    {
        var match = Regex.Match(address, $"/game-images/{userId}/(Games|Playlists)/([^/?#]+)/([^/?#]+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        if (!match.Success) return null;
        var folder = Uri.UnescapeDataString(match.Groups[2].Value);
        var name = Uri.UnescapeDataString(match.Groups[3].Value);
        if (folder is "." or ".." || folder.IndexOfAny(['/', '\\']) >= 0 || name.IndexOfAny(['/', '\\']) >= 0) return null;
        var file = new FileInfo(Path.Combine(EntityRoot(userId, match.Groups[1].Value.StartsWith("P", StringComparison.OrdinalIgnoreCase) ? "Playlist" : "Game"), folder, name));
        return file.Exists ? file : null;
    }

    private List<ReviewedImageDto> Images(int userId, string entityType, string folder, string? main) => ImageTypes
        .Select(type => (Type: type, Path: FindImage(Path.Combine(EntityRoot(userId, entityType), folder), type))).Where(item => item.Path is not null)
        .Select(item => new ReviewedImageDto(item.Type, FileUrl(userId, entityType, folder, item.Path!),
            main is not null && FindImage(main, item.Type) is { } kept && SameFile(new FileInfo(item.Path!), new FileInfo(kept)))).ToList();

    private List<ReviewedImageDto> Current(int userId, string entityType, Owner owner, string folder) => ImageTypes
        .Select((type, index) => (Type: type, Address: owner.Images[index]))
        .Where(item => !string.IsNullOrWhiteSpace(item.Address))
        .Select(item => new ReviewedImageDto(item.Type, LocalFile(userId, item.Address!) is { } file
            ? $"/game-images/{item.Address![(item.Address!.IndexOf("/game-images/", StringComparison.OrdinalIgnoreCase) + 13)..].Split('?', '#')[0]}?v={Version(file)}" : item.Address!, true)).ToList();

    private static string FileUrl(int userId, string entityType, string folder, string path) =>
        $"/game-images/{userId}/{Plural(entityType)}/{Uri.EscapeDataString(folder)}/{Path.GetFileName(path)}?v={Version(new FileInfo(path))}";
    private static string Version(FileInfo file) => file.LastWriteTimeUtc.Ticks.ToString(CultureInfo.InvariantCulture);

    /// <summary>Points every address that opens a file of one folder at the identical file of another, or changes nothing.</summary>
    private async Task<bool> MoveAddressesAsync(int userId, string entityType, string folder, string target, CancellationToken cancellationToken)
    {
        var from = Path.Combine(EntityRoot(userId, entityType), folder);
        var to = Path.Combine(EntityRoot(userId, entityType), target);
        if (!IsRepeated(from, to)) return false;
        var kept = Files(to);
        var pattern = new Regex($"(game-images/{userId}/{Plural(entityType)}/)([^/?#]+)/([^/?#]+).*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        var complete = true;
        string? Move(string? address)
        {
            if (address is null || pattern.Match(address) is not { Success: true } match || Uri.UnescapeDataString(match.Groups[2].Value) != folder) return address;
            var file = Files(from).FirstOrDefault(item => item.Name == Uri.UnescapeDataString(match.Groups[3].Value));
            var same = file is null ? null : kept.Find(item => item.Extension == file.Extension && SameFile(item, file)) ?? kept.Find(item => SameFile(item, file));
            if (same is null) { complete = false; return address; }
            return $"{address[..match.Index]}{match.Groups[1].Value}{Uri.EscapeDataString(target)}/{Uri.EscapeDataString(same.Name)}";
        }
        var marker = $"game-images/{userId}/";
        foreach (var game in await context.Games.Where(game => game.Cover!.Contains(marker) || game.Hero!.Contains(marker) || game.Logo!.Contains(marker)).ToListAsync(cancellationToken))
            (game.Cover, game.Hero, game.Logo) = (Move(game.Cover), Move(game.Hero), Move(game.Logo));
        foreach (var list in await context.Playlists.Where(list => list.CoverUrl!.Contains(marker) || list.HeroUrl!.Contains(marker) || list.LogoUrl!.Contains(marker)).ToListAsync(cancellationToken))
            (list.CoverUrl, list.HeroUrl, list.LogoUrl) = (Move(list.CoverUrl), Move(list.HeroUrl), Move(list.LogoUrl));
        foreach (var user in await context.Users.Where(user => user.AvatarUrl!.Contains(marker)).ToListAsync(cancellationToken)) user.AvatarUrl = Move(user.AvatarUrl);
        // Another spelling of the folder may still be in use: what is left decides.
        if (complete)
        {
            // The picture is the same: nobody edited the game.
            context.PreserveStoredValues = true;
            try { await context.SaveChangesAsync(cancellationToken); }
            finally { context.PreserveStoredValues = false; }
        }
        context.ChangeTracker.Clear();
        return complete && !(await UsageAsync(userId, entityType, FolderNames(userId, entityType), cancellationToken)).Shown.Contains(folder);
    }

    private async Task<(List<Owner> Owners, Dictionary<int, string> Saves, HashSet<string> Shown)> UsageAsync(int userId, string entityType, List<string> folders, CancellationToken cancellationToken)
    {
        var owners = await OwnersAsync(userId, entityType, cancellationToken);
        var saves = ExportNames(entityType, owners);
        // Any account may show a picture of this folder: a playlist takes them from its games.
        var marker = $"game-images/{userId}/";
        var addresses = await context.Games.AsNoTracking().Where(game => game.Cover!.Contains(marker) || game.Hero!.Contains(marker) || game.Logo!.Contains(marker))
            .Select(game => new { A = game.Cover, B = game.Hero, C = game.Logo }).ToListAsync(cancellationToken);
        addresses.AddRange(await context.Playlists.AsNoTracking().Where(list => list.CoverUrl!.Contains(marker) || list.HeroUrl!.Contains(marker) || list.LogoUrl!.Contains(marker))
            .Select(list => new { A = list.CoverUrl, B = list.HeroUrl, C = list.LogoUrl }).ToListAsync(cancellationToken));
        var avatars = await context.Users.AsNoTracking().Where(user => user.AvatarUrl!.Contains(marker)).Select(user => user.AvatarUrl).ToListAsync(cancellationToken);
        var pattern = new Regex($"game-images/{userId}/{Plural(entityType)}/([^/?#]+)/", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        var shown = new HashSet<string>(Names);
        foreach (var address in addresses.SelectMany(item => new[] { item.A, item.B, item.C }).Concat(avatars))
        {
            if (address is null || pattern.Match(address) is not { Success: true } match) continue;
            var name = Uri.UnescapeDataString(match.Groups[1].Value);
            if (folders.Contains(name, Names)) shown.Add(name);
            // An address with other capitals still means one of these folders: leave them all alone.
            else shown.UnionWith(folders.Where(folder => string.Equals(folder, name, StringComparison.OrdinalIgnoreCase)));
        }
        return (owners, saves, shown);
    }

    private async Task<List<Owner>> OwnersAsync(int userId, string entityType, CancellationToken cancellationToken) => entityType == "Playlist"
        ? await context.Playlists.AsNoTracking().Where(list => list.UserId == userId).Select(list => new Owner(list.Id, list.Name, new[] { list.CoverUrl, list.HeroUrl, list.LogoUrl })).ToListAsync(cancellationToken)
        : await context.Games.AsNoTracking().Where(game => game.UserId == userId).Select(game => new Owner(game.Id, game.Name, new[] { game.Cover, game.Hero, game.Logo })).ToListAsync(cancellationToken);

    private static Dictionary<int, string> ExportNames(string entityType, List<Owner> owners) =>
        FolderNameHelper.BuildExportFolderNames(owners.Select(owner => (owner.Id, owner.Name)), entityType == "Playlist" ? "Unknown_Playlist" : "Unknown_Game");

    private static List<FileInfo> Files(string folder) => !Directory.Exists(folder) ? [] : [.. new DirectoryInfo(folder)
        .EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint })];

    private static (int? Id, string? Name) ReadInfo(string folder, string entityType)
    {
        try
        {
            using var info = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(folder, "info.json")));
            int? id = null; string? name = null;
            foreach (var property in info.RootElement.EnumerateObject())
            {
                if (property.Name.Equals(entityType == "Playlist" ? "id" : "gameId", StringComparison.OrdinalIgnoreCase) && property.Value.TryGetInt32(out var value)) id = value;
                if (property.Name.Equals("name", StringComparison.OrdinalIgnoreCase)) name = property.Value.GetString();
            }
            return (id, string.IsNullOrWhiteSpace(name) ? null : name);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException) { return (null, null); }
    }

    private string EntityRoot(int userId, string entityType) => Path.Combine(_root, userId.ToString(CultureInfo.InvariantCulture), Plural(entityType));
    private static string Plural(string entityType) => entityType == "Playlist" ? "Playlists" : "Games";
    private List<string> FolderNames(int userId, string entityType)
    {
        var root = EntityRoot(userId, entityType);
        return Directory.Exists(root) ? [.. new DirectoryInfo(root).EnumerateDirectories().Where(folder => (folder.Attributes & FileAttributes.ReparsePoint) == 0).Select(folder => folder.Name)] : [];
    }
    private static string? FindImage(string folder, string type) => Extensions.Select(extension => Path.Combine(folder, type + extension)).FirstOrDefault(File.Exists);
    private static string? ImageOrigin(string? address)
    {
        var at = address?.IndexOf("/game-images/", StringComparison.OrdinalIgnoreCase) ?? -1;
        return at < 0 ? null : address![..at];
    }
    private static string WithoutSuffix(string folder) => Regex.Replace(folder, @"__gdb_\d+(_\d+)?$", string.Empty);
    private static string Words(string name) => string.Join('|', Regex.Matches(FolderNameHelper.MakeSafeFolderName(name).ToLowerInvariant(), @"[\p{L}\p{N}]+").Select(match => match.Value).Order(StringComparer.Ordinal));

    private static void DeleteDirectory(string path)
    {
        var every = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint };
        foreach (var file in Directory.EnumerateFiles(path, "*", every).ToList()) Retry(() => { File.SetAttributes(file, FileAttributes.Normal); File.Delete(file); });
        foreach (var directory in Directory.EnumerateDirectories(path, "*", every).OrderByDescending(item => item.Length).ToList()) Retry(() => Directory.Delete(directory));
        Retry(() => Directory.Delete(path));
    }
    private static void Retry(Action action)
    {
        for (var attempt = 1; ; attempt++)
        {
            try { action(); return; }
            catch (Exception error) when (attempt < 4 && (error is IOException or UnauthorizedAccessException)) { Thread.Sleep(100 * attempt); }
        }
    }
}
