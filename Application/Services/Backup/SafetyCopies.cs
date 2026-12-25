using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using GamesDatabase.Api.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace GamesDatabase.Api.Application.Services.Backup;

public sealed record RowChange(string Table, string Key, string? After);

/// <summary>What one import did, stored beside the copy taken just before it.</summary>
public sealed record SafetyRecord(
    string Kind, string? Source, DateTime? CopyDate, int Omitted,
    List<RowChange> Added, List<RowChange> Overwritten, List<RowChange> Removed);

public sealed record SafetyCopyInfo(string Id, DateTime CreatedAt, string Kind, string? Source, long Size, int Added, int Overwritten, int Removed, bool CanUndo);

/// <summary>
/// Full copies taken automatically before anything is overwritten. They live beside the database, so
/// they share its persistent volume; only the newest <see cref="Kept"/> of each account are kept.
/// </summary>
public sealed partial class SafetyCopies(GamesDbContext db, IConfiguration configuration)
{
    public const int Kept = 5;

    [GeneratedRegex(@"^\d{8}-\d{9}$")]
    private static partial Regex ValidId();

    // The account's creation date is part of the name: a new account may reuse a deleted one's ID.
    private async Task<string> FolderAsync(int userId, CancellationToken token)
    {
        var created = await db.Users.Where(user => user.Id == userId).Select(user => user.CreatedAt).SingleAsync(token);
        var root = configuration["ImportSafety:Path"];
        if (string.IsNullOrWhiteSpace(root))
            root = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(db.Database.GetDbConnection().DataSource))!, "pre-import-backups");
        return Path.Combine(root, string.Create(CultureInfo.InvariantCulture, $"u{userId}-{created:yyyyMMddHHmmss}"));
    }

    public async Task<string> CreateAsync(int userId, byte[] copy, CancellationToken token)
    {
        var folder = await FolderAsync(userId, token);
        Directory.CreateDirectory(folder);
        var time = DateTime.UtcNow;
        var id = time.ToString("yyyyMMdd-HHmmssfff", CultureInfo.InvariantCulture);
        while (File.Exists(Path.Combine(folder, id + ".csv")))
            id = (time = time.AddMilliseconds(1)).ToString("yyyyMMdd-HHmmssfff", CultureInfo.InvariantCulture);
        await AtomicFile.WriteAsync(Path.Combine(folder, id + ".csv"), copy, token);
        return id;
    }

    public async Task DescribeAsync(int userId, string id, SafetyRecord record, CancellationToken token) =>
        await AtomicFile.WriteAsync(Path.Combine(await FolderAsync(userId, token), id + ".json"), JsonSerializer.SerializeToUtf8Bytes(record), token);

    public async Task<List<SafetyCopyInfo>> ListAsync(int userId, CancellationToken token)
    {
        var folder = await FolderAsync(userId, token);
        if (!Directory.Exists(folder)) return [];
        var result = new List<SafetyCopyInfo>();
        foreach (var file in Directory.GetFiles(folder, "*.csv").OrderByDescending(Path.GetFileName, StringComparer.Ordinal))
        {
            var id = Path.GetFileNameWithoutExtension(file);
            if (!ValidId().IsMatch(id)) continue;
            var record = await ReadRecordAsync(folder, id, token);
            var created = DateTime.ParseExact(id, "yyyyMMdd-HHmmssfff", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);
            result.Add(new(id, created, record?.Kind ?? "import", record?.Source, new FileInfo(file).Length,
                record?.Added.Count ?? 0, record?.Overwritten.Count ?? 0, record?.Removed.Count ?? 0, record is not null));
        }
        // Only the latest operation can be taken back: undoing an older one after later work
        // would bring back rows that have since been written again, and duplicate them.
        var latest = result.FindIndex(copy => copy.CanUndo);
        return [.. result.Select((copy, index) => copy with { CanUndo = index == latest })];
    }

    /// <summary>The copy and what the import after it did; null when the account has no such copy.</summary>
    public async Task<(byte[] Copy, SafetyRecord? Record)?> ReadAsync(int userId, string id, CancellationToken token)
    {
        if (!ValidId().IsMatch(id)) return null;
        var folder = await FolderAsync(userId, token);
        var file = Path.Combine(folder, id + ".csv");
        if (!File.Exists(file)) return null;
        return (await File.ReadAllBytesAsync(file, token), await ReadRecordAsync(folder, id, token));
    }

    private static async Task<SafetyRecord?> ReadRecordAsync(string folder, string id, CancellationToken token)
    {
        var file = Path.Combine(folder, id + ".json");
        if (!File.Exists(file)) return null;
        try { return JsonSerializer.Deserialize<SafetyRecord>(await File.ReadAllBytesAsync(file, token)); }
        catch (JsonException) { return null; }
    }

    public async Task DeleteAsync(int userId, string id)
    {
        var folder = await FolderAsync(userId, CancellationToken.None);
        File.Delete(Path.Combine(folder, id + ".csv"));
        File.Delete(Path.Combine(folder, id + ".json"));
    }

    /// <summary>Runs after the import is committed, so a copy that cannot be deleted must not report it as failed.</summary>
    public async Task PruneAsync(int userId, ILogger logger)
    {
        foreach (var old in (await ListAsync(userId, CancellationToken.None)).Skip(Kept))
        {
            try { await DeleteAsync(userId, old.Id); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(error, "Could not delete an old pre-import copy of user {UserId}", userId);
            }
        }
    }
}
