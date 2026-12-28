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
/// Tells which image folders are in use, by what, and lets the owner keep the pictures of one or
/// delete it. A folder in use is never deleted.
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

    /// <summary>Deletes a folder that nothing uses. Use is checked again now, not when it was listed.</summary>
    public async Task<StorageChange> DeleteAsync(int userId, string entityType, string folderName, CancellationToken cancellationToken = default)
    {
        var path = Path.Combine(EntityRoot(userId, entityType), folderName);
        if (!Directory.Exists(path)) return StorageChange.NotFound;
        var (owners, saves, shown) = await UsageAsync(userId, entityType, FolderNames(userId, entityType), cancellationToken);
        if (saves.Values.Contains(folderName, Names) || shown.Contains(folderName)) return StorageChange.InUse;
        DeleteDirectory(path);
        return StorageChange.Done;
    }

    /// <summary>
    /// Gives a game the pictures of one of its spare folders. The ones it had take their place in the
    /// spare folder, so nothing is lost and the same action undoes it.
    /// </summary>
    public async Task<StorageChange> UseImagesAsync(int userId, string entityType, string folderName, CancellationToken cancellationToken = default)
    {
        var review = (await ReviewAsync(userId, entityType, cancellationToken)).FirstOrDefault(item => item.Folders.Any(folder => Names.Equals(folder.FolderName, folderName)));
        if (review is null) return StorageChange.NotFound;
        var source = review.Folders.First(folder => Names.Equals(folder.FolderName, folderName));
        if (source.InUse) return StorageChange.InUse;
        if (review.OwnerId is not { } ownerId || source.Images.Count == 0) return StorageChange.NothingToUse;

        var root = EntityRoot(userId, entityType);
        var owners = await OwnersAsync(userId, entityType, cancellationToken);
        var target = ExportNames(entityType, owners)[ownerId];
        var from = Path.Combine(root, source.FolderName);
        var to = Path.Combine(root, target);
        Directory.CreateDirectory(to);
        var origin = owners.Single(owner => owner.Id == ownerId).Images.Select(ImageOrigin).FirstOrDefault(value => value is not null)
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
        var savedBy = saves.ToDictionary(entry => entry.Value, entry => entry.Key, Names);
        var names = owners.ToDictionary(owner => owner.Id, owner => owner.Name);
        var savedInfo = new Dictionary<string, (int? Id, string? Name)>(Names);
        // A folder belongs with the one whose words match, or with the game it says it was saved for.
        var byWords = savedBy.GroupBy(entry => Words(names[entry.Value])).ToDictionary(group => group.Key, group => group.Select(entry => entry.Value).ToList());
        var spare = folders.Where(folder => !savedBy.ContainsKey(folder)).ToList();
        var groups = new Dictionary<string, (int? Owner, List<string> Folders)>();
        foreach (var folder in spare)
        {
            var info = savedInfo[folder] = ReadInfo(Path.Combine(EntityRoot(userId, entityType), folder), entityType);
            int? owner = byWords.TryGetValue(Words(WithoutSuffix(folder)), out var matches) && matches.Count == 1 ? matches[0]
                : info.Id is { } id && names.ContainsKey(id) ? id : null;
            var key = owner is null ? "folder:" + Words(folder) : "owner:" + owner;
            if (!groups.TryGetValue(key, out var group)) groups[key] = group = (owner, []);
            group.Folders.Add(folder);
        }
        var reviews = new List<FolderReviewDto>();
        foreach (var (_, group) in groups)
        {
            var inside = new List<string>(group.Folders);
            if (group.Owner is { } owner && folders.FirstOrDefault(folder => Names.Equals(folder, saves[owner])) is { } main) inside.Insert(0, main);
            reviews.Add(new FolderReviewDto(entityType, group.Owner is { } id ? names[id] : savedInfo[inside[0]].Name ?? inside[0].Replace('_', ' '), group.Owner,
                inside.Select(folder => Describe(userId, entityType, folder, savedBy.ContainsKey(folder), shown.Contains(folder), savedInfo.GetValueOrDefault(folder).Name)).ToList()));
        }
        return [.. reviews.OrderBy(review => review.OwnerId is null).ThenBy(review => review.Name, StringComparer.CurrentCultureIgnoreCase)];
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

    private ReviewedFolderDto Describe(int userId, string entityType, string folder, bool saves, bool shows, string? savedName)
    {
        var path = Path.Combine(EntityRoot(userId, entityType), folder);
        var files = new DirectoryInfo(path).EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint }).ToList();
        var images = ImageTypes.Select(type => (Type: type, Path: FindImage(path, type))).Where(item => item.Path is not null).Select(item =>
        {
            var file = new FileInfo(item.Path!);
            return new ReviewedImageDto(item.Type, $"/game-images/{userId}/{Plural(entityType)}/{Uri.EscapeDataString(folder)}/{file.Name}?v={file.LastWriteTimeUtc.Ticks.ToString(CultureInfo.InvariantCulture)}", file.Length);
        }).ToList();
        return new ReviewedFolderDto(folder, saves, shows, images, files.Sum(file => file.Length), files.Count, files.Count == 0 ? null : files.Max(file => file.LastWriteTimeUtc), savedName);
    }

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
