using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;
using GamesDatabase.Api.Application.Interfaces;
using GamesDatabase.Api.Configuration;
using GamesDatabase.Api.Contracts;
using GamesDatabase.Api.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace GamesDatabase.Api.Application.Services;

public sealed class CompanionGameService(GamesDbContext db, IGameService games, ISteamSyncService steam,
    IMetadataAutofillJobService autofill, ILogger<CompanionGameService> logger)
{
    private static readonly ConcurrentDictionary<int, SemaphoreSlim> Gates = new();
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        PropertyNameCaseInsensitive = false,
        NumberHandling = JsonNumberHandling.Strict,
        RespectRequiredConstructorParameters = true,
        MaxDepth = 8
    };

    public async Task<CompanionGameResult> CreateAsync(int userId, Guid grantId, JsonElement body, CancellationToken token)
    {
        CompanionGameRequest? input;
        try { input = body.Deserialize<CompanionGameRequest>(Options); }
        catch (JsonException) { return new(CompanionGameStatus.Invalid); }
        var name = input?.Name?.Trim();
        if (input is null || input.CatalogId == Guid.Empty || input.RequestId == Guid.Empty ||
            name is null || name.Length is < 1 or > 200 || input.Name!.Any(char.IsControl) || input.SteamAppId is <= 0)
            return new(CompanionGameStatus.Invalid);

        var gate = Gates.GetOrAdd(userId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(token);
        try
        {
            if (!await db.CompanionAccounts.AsNoTracking().AnyAsync(x => x.UserId == userId && x.CatalogId == input.CatalogId, token))
                return new(CompanionGameStatus.CatalogChanged);

            var owned = db.Games.AsNoTracking().Where(x => x.UserId == userId);
            var replay = await owned.Where(x => x.CreationRequestId == input.RequestId)
                .Select(x => new { x.Id, x.Name, x.SteamAppId }).SingleOrDefaultAsync(token);
            if (replay is not null)
                return replay.Name == name && replay.SteamAppId == input.SteamAppId
                    ? await Result(replay.Id, false) : new(CompanionGameStatus.Invalid);
            var existing = input.SteamAppId is null ? null :
                await owned.Where(x => x.SteamAppId == input.SteamAppId).Select(x => (int?)x.Id).FirstOrDefaultAsync(token);
            if (existing is null)
            {
                var candidates = await owned.Where(x => x.SteamAppId == null || x.SteamAppId == input.SteamAppId)
                    .Select(x => new { x.Id, x.Name }).ToListAsync(token);
                var matches = candidates.Where(x => string.Equals(x.Name.Trim(), name, StringComparison.OrdinalIgnoreCase)).Take(2).ToList();
                if (matches.Count == 1) existing = matches[0].Id;
            }
            if (existing is not null) return await Result(existing.Value, false);

            var now = DateTime.UtcNow;
            if (!await db.CompanionGrants.AsNoTracking().AnyAsync(x => x.Id == grantId && x.UserId == userId &&
                x.RevokedAt == null && x.AccessExpiresAt > now && x.LastUsedAt > CompanionLifetime.UnusedSince(now), token))
                return new(CompanionGameStatus.Unauthorized);

            if (input.SteamAppId is int appId)
            {
                var imported = await steam.AddStoreGameAsync(userId, appId, fallbackName: name);
                if (imported.GdbGameId is not int id || imported.Action == "error") return new(CompanionGameStatus.Invalid);
                return await Result(id, imported.Action == "created");
            }

            var status = await DefaultGameStatus.FindAsync(db, userId);
            if (status is null) return new(CompanionGameStatus.Invalid);
            var created = await games.CreateGameAsync(new GameCreateDto
                { Name = name, StatusId = status.Id, CreationRequestId = input.RequestId }, userId);
            if (!created.Success || created.Data is null) return new(CompanionGameStatus.Invalid);
            return await Result(created.Data.Id, true);
        }
        finally { gate.Release(); }

        async Task<CompanionGameResult> Result(int id, bool created)
        {
            if (created)
            {
                try { await autofill.QueueQuietAsync(userId, id, token); }
                catch (Exception error) when (error is DbUpdateException or SqliteException)
                {
                    logger.LogWarning("Companion metadata queue failed ({FailureType})", error.GetType().Name);
                }
            }
            var game = await db.Games.AsNoTracking().Where(x => x.UserId == userId && x.Id == id)
                .Select(x => new CompanionGameResponse(x.Id, x.Name, x.Platform == null ? null : x.Platform.Name, x.SteamAppId, created))
                .SingleAsync(token);
            return new(CompanionGameStatus.Success, game);
        }
    }
}

public sealed record CompanionGameRequest(Guid CatalogId, Guid RequestId, string? Name, int? SteamAppId);
public sealed record CompanionGameResponse(int Id, string Name, string? Platform, int? SteamAppId, bool Created);
public enum CompanionGameStatus { Success, Invalid, CatalogChanged, Unauthorized }
public sealed record CompanionGameResult(CompanionGameStatus Status, CompanionGameResponse? Response = null);
