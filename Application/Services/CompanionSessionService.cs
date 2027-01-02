using System.Data;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using GamesDatabase.Api.Contracts;
using GamesDatabase.Api.Configuration;
using GamesDatabase.Api.Domain.Entities;
using GamesDatabase.Api.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace GamesDatabase.Api.Application.Services;

public sealed partial class CompanionSessionService(GamesDbContext db)
{
    public const int MaxBatch = 200;
    public const int MaxRequestBytes = 131_072;
    private const long MaxDuration = 366L * 24 * 60 * 60;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        PropertyNameCaseInsensitive = false,
        NumberHandling = JsonNumberHandling.Strict,
        RespectRequiredConstructorParameters = true,
        MaxDepth = 8
    };

    public async Task<CompanionBatchResult> SaveAsync(int userId, Guid grantId, JsonElement body, CancellationToken token)
    {
        CompanionSessionBatchRequest? batch;
        try { batch = body.Deserialize<CompanionSessionBatchRequest>(JsonOptions); }
        catch (JsonException) { return CompanionBatchResult.Invalid; }
        if (batch?.Sessions is not { Count: > 0 and <= MaxBatch } inputs) return CompanionBatchResult.Invalid;
        var now = DateTimeOffset.UtcNow;
        var rows = new List<CompanionSession>(inputs.Count);
        var ids = new HashSet<Guid>();
        foreach (var input in inputs)
        {
            if (input is null || !TryNormalize(input, userId, now, out var row) || !ids.Add(row.SessionId))
                return CompanionBatchResult.Invalid;
            rows.Add(row);
        }

        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, token);
        // Recheck the grant under the same writer transaction as the batch.
        var current = DateTime.UtcNow;
        var grantIsActive = await db.CompanionGrants.AsNoTracking().AnyAsync(x =>
            x.Id == grantId && x.UserId == userId && x.RevokedAt == null && x.AccessExpiresAt > current
            && x.LastUsedAt > CompanionLifetime.UnusedSince(current), token);
        if (!grantIsActive) return CompanionBatchResult.Unauthorized;

        if (!await db.CompanionAccounts.AsNoTracking().AnyAsync(x => x.UserId == userId && x.CatalogId == batch.CatalogId, token))
            return new(CompanionBatchStatus.CatalogChanged);
        var gameIds = rows.Where(x => x.GameId != null).Select(x => x.GameId!.Value).Distinct().ToList();
        var known = await db.Games.AsNoTracking().Where(x => x.UserId == userId && gameIds.Contains(x.Id)).Select(x => x.Id).ToListAsync(token);
        if (known.Count != gameIds.Count) return new(CompanionBatchStatus.UnknownGames, GameIds: [.. gameIds.Except(known).Order()]);

        var existing = await db.CompanionSessions.Where(x => x.UserId == userId && ids.Contains(x.SessionId))
            .ToDictionaryAsync(x => x.SessionId, token);
        var added = 0;
        var completed = 0;
        var updated = 0;
        var unchanged = 0;
        var conflicts = new List<Guid>();
        foreach (var row in rows)
        {
            if (!existing.TryGetValue(row.SessionId, out var old))
            {
                db.CompanionSessions.Add(row);
                added++;
                continue;
            }
            if (old.Source != row.Source || old.SourceGameId != row.SourceGameId
                || old.StartUnixSeconds != row.StartUnixSeconds)
                { conflicts.Add(row.SessionId); continue; }
            var nameAdded = old.Name is null && row.Name is not null;
            if (nameAdded) old.Name = row.Name;
            var moved = old.GameId != row.GameId;
            old.GameId = row.GameId;
            if (row.EndUnixSeconds is not null && (old.EndUnixSeconds is null || row.EndUnixSeconds > old.EndUnixSeconds))
            {
                old.EndUnixSeconds = row.EndUnixSeconds;
                old.DurationSeconds = row.DurationSeconds;
                completed++;
            }
            else if (row.EndUnixSeconds is null || row.EndUnixSeconds < old.EndUnixSeconds ||
                     old.EndUnixSeconds == row.EndUnixSeconds && old.DurationSeconds == row.DurationSeconds)
            {
                if (nameAdded || moved) updated++;
                else unchanged++;
            }
            else conflicts.Add(row.SessionId);
        }
        // Nothing has been saved yet: the whole batch is discarded.
        if (conflicts.Count > 0) return new(CompanionBatchStatus.Conflict, SessionIds: conflicts);
        await db.SaveChangesAsync(token);
        await tx.CommitAsync(token);
        return new CompanionBatchResult(CompanionBatchStatus.Success, new(added, completed, unchanged, updated));
    }

    private static bool TryNormalize(CompanionSessionInput input, int userId, DateTimeOffset now, out CompanionSession row)
    {
        row = null!;
        if (input.SessionId == Guid.Empty || input.GameId is <= 0 || input.Source is null || input.SourceGameId is null ||
            input.Name is { } name && (name.Length > 256 || string.IsNullOrWhiteSpace(name) ||
                name.Any(char.IsControl) || name.IndexOfAny(['/', '\\']) >= 0) ||
            !ValidSourceId(input.Source, input.SourceGameId) || !TryUtc(input.StartUtc, out var start) ||
            start < DateTimeOffset.UnixEpoch || start > now.AddDays(1) ||
            input.DurationSeconds is < 0 or > MaxDuration) return false;
        DateTimeOffset? end = null;
        if (input.EndUtc is not null)
        {
            if (!TryUtc(input.EndUtc, out var parsed) || parsed < start || parsed > now.AddDays(1) ||
                parsed - start > TimeSpan.FromSeconds(MaxDuration) || input.DurationSeconds > (parsed - start).TotalSeconds)
                return false;
            end = parsed;
        }
        else if (input.DurationSeconds != 0) return false;
        row = new CompanionSession
        {
            UserId = userId, SessionId = input.SessionId, Source = input.Source, SourceGameId = input.SourceGameId,
            GameId = input.GameId, Name = input.Name, StartUnixSeconds = start.ToUnixTimeSeconds(),
            EndUnixSeconds = end?.ToUnixTimeSeconds(), DurationSeconds = input.DurationSeconds
        };
        return true;
    }

    private static bool ValidSourceId(string source, string id) => source switch
    {
        "steam" or "steam-shortcut" => SteamIdPattern().IsMatch(id)
            && ulong.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number > 0
            && id == number.ToString(CultureInfo.InvariantCulture),
        "playnite" => Guid.TryParseExact(id, "D", out var guid) && guid != Guid.Empty && id == guid.ToString("D"),
        _ => false
    };

    private static bool TryUtc(string? value, out DateTimeOffset date) =>
        DateTimeOffset.TryParseExact(value, "yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out date);

    [GeneratedRegex(@"\A[0-9]{1,20}\z", RegexOptions.CultureInvariant)]
    private static partial Regex SteamIdPattern();
}

public enum CompanionBatchStatus { Success, Invalid, CatalogChanged, UnknownGames, Conflict, Unauthorized }
public sealed record CompanionBatchResult(CompanionBatchStatus Status, CompanionSessionBatchResponse? Response = null,
    IReadOnlyList<int>? GameIds = null, IReadOnlyList<Guid>? SessionIds = null)
{
    public static readonly CompanionBatchResult Invalid = new(CompanionBatchStatus.Invalid);
    public static readonly CompanionBatchResult Unauthorized = new(CompanionBatchStatus.Unauthorized);
}
