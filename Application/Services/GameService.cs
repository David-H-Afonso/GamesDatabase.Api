using System.Text.Json;
using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using GamesDatabase.Api.Application.Interfaces;
using GamesDatabase.Api.Application.Mapping;
using GamesDatabase.Api.Common;
using GamesDatabase.Api.Contracts;
using GamesDatabase.Api.Domain.Entities;
using GamesDatabase.Api.Infrastructure.Persistence;
using GamesDatabase.Api.Application.Services.Steam;

namespace GamesDatabase.Api.Application.Services;

public class GameService : IGameService
{
    private const int MaxManualPlaytimeMinutes = GamePlaytime.MaximumManualMinutes;
    private readonly GamesDbContext _context;
    private readonly IGameHistoryService _historyService;

    public GameService(
        GamesDbContext context,
        IGameHistoryService historyService)
    {
        _context = context;
        _historyService = historyService;
    }

    public Task<GameServiceResult<PagedResult<GameDto>>> GetGamesAsync(GameQueryParameters parameters, int userId, CancellationToken cancellationToken = default, IReadOnlyList<int>? withinGameIds = null) =>
        SqliteReadCancellation.RunAsync(_context, () => ReadGamesAsync(parameters, userId, withinGameIds, cancellationToken), cancellationToken);

    private async Task<GameServiceResult<PagedResult<GameDto>>> ReadGamesAsync(GameQueryParameters parameters, int userId, IReadOnlyList<int>? withinGameIds, CancellationToken cancellationToken)
    {
        var page = Math.Clamp(parameters.Page, 1, 1_000_000);
        var pageSize = Math.Clamp(parameters.PageSize, 1, 200);
        var activity = Activity.Current;
        activity?.SetTag("gdb.library.page_size", pageSize);
        activity?.SetTag("gdb.library.stage", "prepareQuery");
        try
        {
            if (!string.IsNullOrWhiteSpace(parameters.NameSearchJson)) parameters.NameSearch = NameSearchMatching.Read(parameters.NameSearchJson);
            var searchError = NameSearchMatching.Validate(parameters.NameSearch);
            if (searchError is not null) return GameServiceResult<PagedResult<GameDto>>.BadRequest(searchError);
            if (parameters.MaxStory is < 0) return GameServiceResult<PagedResult<GameDto>>.BadRequest("Maximum story duration cannot be negative.");
        }
        catch (Exception exception) when (exception is JsonException or ArgumentException)
        {
            return GameServiceResult<PagedResult<GameDto>>.BadRequest("Invalid name-search configuration.");
        }
        var usesTextSearch = parameters.NameSearch is not null || !string.IsNullOrWhiteSpace(parameters.Search);
        activity?.SetTag("gdb.library.query", usesTextSearch ? "textSearch" : "list");

        var query = _context.Games
            .AsNoTracking()
            .Where(g => g.UserId == userId)
            .Include(g => g.Status)
            .Include(g => g.GamePlayWiths)
                .ThenInclude(gpw => gpw.PlayWith)
            .Include(g => g.PlayedStatus)
            .AsQueryable();

        if (withinGameIds is not null) query = query.Where(g => withinGameIds.Contains(g.Id));

        query = ApplyTraditionalFilters(query, parameters, userId);
        query = ApplyTraditionalSorting(query, parameters);
        query = SteamAchievementProgress.ApplyFilters(query, _context, userId, parameters.FullCompletion, parameters.AllAchievements);
        activity?.SetTag("gdb.library.stage", "countMatches");
        var phaseStarted = Stopwatch.GetTimestamp();
        var totalCount = await query.CountAsync(cancellationToken);
        activity?.SetTag("gdb.library.count_ms", (long)Stopwatch.GetElapsedTime(phaseStarted).TotalMilliseconds);

        activity?.SetTag("gdb.library.stage", "loadPage");
        phaseStarted = Stopwatch.GetTimestamp();
        List<Game> games;
        if (withinGameIds is not null && string.Equals(parameters.SortBy, "playlist", StringComparison.OrdinalIgnoreCase))
        {
            // The order of the list is not in the games: page over its ids and load only those games.
            var matching = (await query.Select(g => g.Id).ToListAsync(cancellationToken)).ToHashSet();
            var ordered = parameters.SortDescending ? withinGameIds.Reverse() : withinGameIds;
            var pageIds = ordered.Where(matching.Contains).Skip((page - 1) * pageSize).Take(pageSize).ToList();
            var byId = await query.Where(g => pageIds.Contains(g.Id)).ToDictionaryAsync(g => g.Id, cancellationToken);
            games = pageIds.Where(byId.ContainsKey).Select(id => byId[id]).ToList();
        }
        else
        {
            games = await query
                .Skip((page - 1) * pageSize)
                .Take(pageSize)
                .ToListAsync(cancellationToken);
        }
        await _context.AttachPlatformsAsync(games);
        activity?.SetTag("gdb.library.page_ms", (long)Stopwatch.GetElapsedTime(phaseStarted).TotalMilliseconds);

        cancellationToken.ThrowIfCancellationRequested();
        var gameDtos = games.Select(g => g.ToDto()).ToList();
        activity?.SetTag("gdb.library.stage", "loadAchievementProgress");
        await SteamAchievementProgress.FillGamesAsync(_context, gameDtos, userId, cancellationToken);

        activity?.SetTag("gdb.library.stage", "writeResponse");
        return GameServiceResult<PagedResult<GameDto>>.Ok(new PagedResult<GameDto>
        {
            Data = gameDtos,
            TotalCount = totalCount,
            Page = page,
            PageSize = pageSize
        });
    }

    public Task<GameSummaryDto> GetSummaryAsync(int userId, CancellationToken cancellationToken = default) =>
        SqliteReadCancellation.RunAsync(_context, () => ReadSummaryAsync(userId, cancellationToken), cancellationToken);

    private async Task<GameSummaryDto> ReadSummaryAsync(int userId, CancellationToken cancellationToken)
    {
        var games = _context.Games
            .AsNoTracking()
            .Where(g => g.UserId == userId);

        var counts = await games
            .GroupBy(g => g.StatusId)
            .Select(group => new { StatusId = group.Key, Count = group.Count() })
            .ToListAsync(cancellationToken);

        var statusNames = await _context.GameStatuses
            .AsNoTracking()
            .Where(status => status.UserId == userId && counts.Select(item => item.StatusId).Contains(status.Id))
            .ToDictionaryAsync(status => status.Id, status => status.Name, cancellationToken);

        return new GameSummaryDto
        {
            TotalGames = counts.Sum(item => item.Count),
            LastUpdatedAt = await games.Select(game => (DateTime?)game.UpdatedAt).MaxAsync(cancellationToken),
            ByStatus = counts
                .OrderBy(item => statusNames.TryGetValue(item.StatusId, out var name) ? name : string.Empty)
                .Select(item => new GameSummaryStatusDto
                {
                    StatusId = item.StatusId,
                    StatusName = statusNames.TryGetValue(item.StatusId, out var name) ? name : item.StatusId.ToString(),
                    Count = item.Count
                })
                .ToList()
        };
    }

    public async Task<GameDto?> GetGameByIdAsync(int id, int userId)
    {
        var game = await _context.Games
            .Where(g => g.UserId == userId)
            .Include(g => g.Status)
            .Include(g => g.Platform)
            .Include(g => g.GamePlayWiths)
                .ThenInclude(gpw => gpw.PlayWith)
            .Include(g => g.PlayedStatus)
            .FirstOrDefaultAsync(g => g.Id == id);

        if (game == null)
            return null;

        var gameDto = game.ToDto();
        await SteamAchievementProgress.FillGamesAsync(_context, [gameDto], userId);

        return gameDto;
    }

    public async Task<GameServiceResult<GameDto>> UpdateGameStatusAsync(int id, int statusId, int userId)
    {
        var gameExists = await _context.Games.AnyAsync(game => game.Id == id && game.UserId == userId);
        if (!gameExists)
        {
            return GameServiceResult<GameDto>.NotFoundResult();
        }

        var statusExists = await _context.GameStatuses.AnyAsync(status => status.Id == statusId && status.UserId == userId);
        if (!statusExists)
        {
            return GameServiceResult<GameDto>.BadRequest("Invalid StatusId for current user");
        }

        await using var transaction = await _context.Database.BeginTransactionAsync();
        var updateResult = await UpdateGameAsync(
            id,
            JsonSerializer.SerializeToElement(new { statusId }),
            userId);

        if (updateResult.NotFound)
        {
            await transaction.RollbackAsync();
            return GameServiceResult<GameDto>.NotFoundResult();
        }

        if (!updateResult.Success)
        {
            await transaction.RollbackAsync();
            return GameServiceResult<GameDto>.BadRequest(updateResult.Error ?? "Unable to update game status");
        }

        await transaction.CommitAsync();

        var updatedGame = await GetGameByIdAsync(id, userId);
        return updatedGame is null
            ? GameServiceResult<GameDto>.NotFoundResult()
            : GameServiceResult<GameDto>.Ok(updatedGame);
    }

    public async Task<GameServiceResult<GameDto>> CreateGameAsync(GameCreateDto gameDto, int userId)
    {
        if (gameDto.CreationRequestId == Guid.Empty)
            return GameServiceResult<GameDto>.BadRequest("CreationRequestId must be a non-empty UUID.");
        if (gameDto.ManualCompletion is not null && !ManualGameCompletion.IsValid(gameDto.ManualCompletion))
            return GameServiceResult<GameDto>.BadRequest("manualCompletion must be none, completed or full.");
        var creationHash = gameDto.CreationRequestId.HasValue
            ? Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(JsonSerializer.Serialize(gameDto))))
            : null;
        async Task<GameServiceResult<GameDto>?> FindCreatedRow()
        {
            if (!gameDto.CreationRequestId.HasValue) return null;
            var existing = await _context.Games.AsNoTracking().Where(game => game.UserId == userId && game.CreationRequestId == gameDto.CreationRequestId).Select(game => new { game.Id, game.CreationRequestHash }).SingleOrDefaultAsync();
            if (existing is null) return null;
            if (existing.CreationRequestHash != creationHash) return GameServiceResult<GameDto>.ConflictResult("This draft row was already created with different fields. Review the existing game before adding another.");
            var created = await GetGameByIdAsync(existing.Id, userId);
            return created is null ? GameServiceResult<GameDto>.NotFoundResult() : GameServiceResult<GameDto>.Ok(created);
        }
        var replay = await FindCreatedRow();
        if (replay is not null) return replay;

        var statusExists = await _context.GameStatuses
            .AnyAsync(s => s.Id == gameDto.StatusId && s.UserId == userId);
        if (!statusExists)
            return GameServiceResult<GameDto>.BadRequest("Invalid StatusId for current user");

        if (gameDto.PlatformId.HasValue)
        {
            var platformExists = await _context.GamePlatforms
                .AnyAsync(p => p.Id == gameDto.PlatformId.Value && p.UserId == userId);
            if (!platformExists)
                return GameServiceResult<GameDto>.BadRequest("Invalid PlatformId for current user");
        }

        if (gameDto.PlayedStatusId.HasValue)
        {
            var playedStatusExists = await _context.GamePlayedStatuses
                .AnyAsync(ps => ps.Id == gameDto.PlayedStatusId.Value && ps.UserId == userId);
            if (!playedStatusExists)
                return GameServiceResult<GameDto>.BadRequest("Invalid PlayedStatusId for current user");
        }

        var manualPlaytimeValidation = ValidateManualPlaytime(gameDto.ManualPlaytimeMinutes);
        if (manualPlaytimeValidation != null)
        {
            return GameServiceResult<GameDto>.BadRequest(manualPlaytimeValidation);
        }

        var validPlayWithIds = new List<int>();
        if (gameDto.PlayWithIds != null && gameDto.PlayWithIds.Any())
        {
            validPlayWithIds = await _context.GamePlayWiths
                .Where(pw => gameDto.PlayWithIds.Contains(pw.Id) && pw.UserId == userId)
                .Select(pw => pw.Id)
                .ToListAsync();

            if (validPlayWithIds.Count != gameDto.PlayWithIds.Count)
                return GameServiceResult<GameDto>.BadRequest("One or more PlayWithIds are invalid for current user");

        }
        // Validate the entire owned catalog before persisting a game. A rejected
        // row must not leave a created record that a retry could duplicate.
        var game = gameDto.ToEntity();
        game.UserId = userId;
        game.CreationRequestId = gameDto.CreationRequestId;
        game.CreationRequestHash = creationHash;
        foreach (var playWithId in validPlayWithIds) game.GamePlayWiths.Add(new GamePlayWithMapping { PlayWithId = playWithId });
        await using var transaction = await _context.Database.BeginTransactionAsync();
        _context.Games.Add(game);
        try { await _context.SaveChangesAsync(); }
        catch (DbUpdateException error) when (gameDto.CreationRequestId.HasValue && error.InnerException is Microsoft.Data.Sqlite.SqliteException { SqliteExtendedErrorCode: 2067 })
        {
            await transaction.RollbackAsync();
            _context.ChangeTracker.Clear();
            var duplicate = await FindCreatedRow();
            if (duplicate is not null) return duplicate;
            throw;
        }

        // Cargar las relaciones para el DTO de respuesta
        await _context.Entry(game)
            .Reference(g => g.Status)
            .LoadAsync();
        await _context.Entry(game)
            .Reference(g => g.Platform)
            .LoadAsync();
        await _context.Entry(game)
            .Collection(g => g.GamePlayWiths)
            .LoadAsync();
        await _context.Entry(game)
            .Reference(g => g.PlayedStatus)
            .LoadAsync();

        foreach (var gpw in game.GamePlayWiths)
        {
            await _context.Entry(gpw)
                .Reference(m => m.PlayWith)
                .LoadAsync();
        }

        await _historyService.RecordCreatedAsync(game, userId);
        await transaction.CommitAsync();

        return GameServiceResult<GameDto>.Ok(game.ToDto());
    }

    public async Task<GameServiceResult> UpdateGameAsync(int id, JsonElement gameDto, int userId)
    {
        var game = await _context.Games
            .Include(g => g.Status)
            .Include(g => g.Platform)
            .Include(g => g.PlayedStatus)
            .FirstOrDefaultAsync(g => g.Id == id && g.UserId == userId);

        if (game == null)
            return GameServiceResult.NotFoundResult();

        // Validate every incoming catalog reference before touching the tracked
        // game, its mappings, timestamps or history. An ID-only FK is not ownership.
        if (gameDto.ValueKind != JsonValueKind.Object)
            return GameServiceResult.BadRequest("Game updates must be a JSON object.");
        string? manualCompletion = null;
        bool? legacyCompletion = null;
        if (gameDto.TryGetProperty("manualCompletion", out var manualCompletionElement))
        {
            if (manualCompletionElement.ValueKind != JsonValueKind.String || !ManualGameCompletion.IsValid(manualCompletionElement.GetString()))
                return GameServiceResult.BadRequest("manualCompletion must be none, completed or full.");
            manualCompletion = manualCompletionElement.GetString();
        }
        else if (gameDto.TryGetProperty("isManuallyCompleted", out var legacyCompletionElement))
        {
            if (legacyCompletionElement.ValueKind is not (JsonValueKind.True or JsonValueKind.False or JsonValueKind.Null))
                return GameServiceResult.BadRequest("isManuallyCompleted must be a boolean.");
            legacyCompletion = legacyCompletionElement.ValueKind == JsonValueKind.True;
        }
        foreach (var (field, label) in new[] { ("statusId", "StatusId"), ("platformId", "PlatformId"), ("playedStatusId", "PlayedStatusId") })
        {
            if (!gameDto.TryGetProperty(field, out var value) || value.ValueKind == JsonValueKind.Null) continue;
            if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out var referenceId) || referenceId <= 0)
                return GameServiceResult.BadRequest($"Invalid {label} for current user");
            var owned = field switch
            {
                "statusId" => await _context.GameStatuses.AnyAsync(status => status.Id == referenceId && status.UserId == userId),
                "platformId" => await _context.GamePlatforms.AnyAsync(platform => platform.Id == referenceId && platform.UserId == userId),
                _ => await _context.GamePlayedStatuses.AnyAsync(playedStatus => playedStatus.Id == referenceId && playedStatus.UserId == userId)
            };
            if (!owned) return GameServiceResult.BadRequest($"Invalid {label} for current user");
        }
        List<int>? validatedPlayWithIds = null;
        if (gameDto.TryGetProperty("playWithIds", out var requestedPlayWithIds))
        {
            validatedPlayWithIds = [];
            if (requestedPlayWithIds.ValueKind is not (JsonValueKind.Array or JsonValueKind.Null))
                return GameServiceResult.BadRequest("PlayWithIds must be an array or null.");
            if (requestedPlayWithIds.ValueKind == JsonValueKind.Array)
            {
                foreach (var value in requestedPlayWithIds.EnumerateArray())
                {
                    if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out var referenceId) || referenceId <= 0)
                        return GameServiceResult.BadRequest("Invalid PlayWithIds for current user");
                    validatedPlayWithIds.Add(referenceId);
                }
                validatedPlayWithIds = validatedPlayWithIds.Distinct().ToList();
                if (await _context.GamePlayWiths.CountAsync(value => value.UserId == userId && validatedPlayWithIds.Contains(value.Id)) != validatedPlayWithIds.Count)
                    return GameServiceResult.BadRequest("Invalid PlayWithIds for current user");
            }
        }

        // Capturar nombres legibles ANTES de aplicar cambios (para historial)
        var oldStatusName = game.Status?.Name;
        var oldPlatformName = game.Platform?.Name;
        var oldPlayedStatusName = game.PlayedStatus?.Name;

        string? newStatusName = oldStatusName;
        string? newPlatformName = oldPlatformName;
        string? newPlayedStatusName = oldPlayedStatusName;

        if (gameDto.TryGetProperty("statusId", out var statusIdForHistory) && statusIdForHistory.ValueKind != JsonValueKind.Null)
        {
            var newStatusId = statusIdForHistory.GetInt32();
            if (newStatusId != game.StatusId)
            {
                var newStatus = await _context.GameStatuses.FirstOrDefaultAsync(s => s.Id == newStatusId && s.UserId == userId);
                newStatusName = newStatus?.Name;
            }
        }

        if (gameDto.TryGetProperty("platformId", out var platformIdForHistory))
        {
            var newPlatformId = platformIdForHistory.ValueKind == JsonValueKind.Null ? (int?)null : platformIdForHistory.GetInt32();
            if (newPlatformId != game.PlatformId)
            {
                newPlatformName = newPlatformId.HasValue
                    ? (await _context.GamePlatforms.FirstOrDefaultAsync(p => p.Id == newPlatformId.Value && p.UserId == userId))?.Name
                    : null;
            }
        }

        if (gameDto.TryGetProperty("playedStatusId", out var playedStatusIdForHistory))
        {
            var newPlayedStatusId = playedStatusIdForHistory.ValueKind == JsonValueKind.Null ? (int?)null : playedStatusIdForHistory.GetInt32();
            if (newPlayedStatusId != game.PlayedStatusId)
            {
                newPlayedStatusName = newPlayedStatusId.HasValue
                    ? (await _context.GamePlayedStatuses.FirstOrDefaultAsync(ps => ps.Id == newPlayedStatusId.Value && ps.UserId == userId))?.Name
                    : null;
            }
        }

        // Snapshot inmutable para el historial (antes de mutar game)
        var snapshot = HistorySnapshot(game);

        // Actualizar solo los campos que están presentes en el JSON
        if (gameDto.TryGetProperty("statusId", out var statusIdElement) && statusIdElement.ValueKind != JsonValueKind.Null)
        {
            game.StatusId = statusIdElement.GetInt32();
        }

        if (gameDto.TryGetProperty("name", out var nameElement) && nameElement.ValueKind != JsonValueKind.Null)
        {
            game.Name = nameElement.GetString() ?? string.Empty;
        }

        if (gameDto.TryGetProperty("grade", out var gradeElement))
        {
            game.Grade = gradeElement.ValueKind == JsonValueKind.Null ? null : gradeElement.GetInt32();
        }

        if (gameDto.TryGetProperty("critic", out var criticElement))
        {
            game.Critic = criticElement.ValueKind == JsonValueKind.Null ? null : criticElement.GetInt32();
        }

        if (gameDto.TryGetProperty("criticProvider", out var criticProviderElement))
        {
            game.CriticProvider = criticProviderElement.ValueKind == JsonValueKind.Null ? null : criticProviderElement.GetString();
        }

        if (gameDto.TryGetProperty("story", out var storyElement))
        {
            game.Story = storyElement.ValueKind == JsonValueKind.Null ? null : storyElement.GetInt32();
        }

        if (gameDto.TryGetProperty("completion", out var completionElement))
        {
            game.Completion = completionElement.ValueKind == JsonValueKind.Null ? null : completionElement.GetInt32();
        }

        if (gameDto.TryGetProperty("platformId", out var platformIdElement))
        {
            game.PlatformId = platformIdElement.ValueKind == JsonValueKind.Null ? null : platformIdElement.GetInt32();
        }

        if (gameDto.TryGetProperty("released", out var releasedElement))
        {
            game.Released = releasedElement.ValueKind == JsonValueKind.Null ? null : releasedElement.GetString();
        }

        if (gameDto.TryGetProperty("started", out var startedElement))
        {
            game.Started = startedElement.ValueKind == JsonValueKind.Null ? null : startedElement.GetString();
        }

        if (gameDto.TryGetProperty("finished", out var finishedElement))
        {
            var finishedValue = finishedElement.ValueKind == JsonValueKind.Null ? null : finishedElement.GetString();
            if (game.Finished != finishedValue)
            {
                game.SteamFinishedSource = string.IsNullOrWhiteSpace(finishedValue) ? null : "manual";
            }
            game.Finished = finishedValue;
        }

        if (gameDto.TryGetProperty("developer", out var developerElement))
        {
            if (developerElement.ValueKind is not (JsonValueKind.String or JsonValueKind.Null)) return GameServiceResult.BadRequest("Developer must be text or null.");
            var developer = developerElement.ValueKind == JsonValueKind.Null ? null : developerElement.GetString()?.Trim();
            if (developer?.Length > 150) return GameServiceResult.BadRequest("Developer must contain at most 150 characters.");
            game.Developer = string.IsNullOrWhiteSpace(developer) ? null : developer;
        }

        if (gameDto.TryGetProperty("comment", out var commentElement))
        {
            game.Comment = commentElement.ValueKind == JsonValueKind.Null ? null : commentElement.GetString();
        }

        if (validatedPlayWithIds is not null)
        {
            var existingMappings = await _context.GamePlayWithMappings
                .Where(gpw => gpw.GameId == id)
                .ToListAsync();
            _context.GamePlayWithMappings.RemoveRange(existingMappings);

            foreach (var playWithId in validatedPlayWithIds)
            {
                _context.GamePlayWithMappings.Add(new GamePlayWithMapping
                {
                    GameId = id,
                    PlayWithId = playWithId
                });
            }

            _context.Entry(game).State = EntityState.Modified;
        }

        if (gameDto.TryGetProperty("playedStatusId", out var playedStatusIdElement))
        {
            game.PlayedStatusId = playedStatusIdElement.ValueKind == JsonValueKind.Null ? null : playedStatusIdElement.GetInt32();
        }

        if (gameDto.TryGetProperty("logo", out var logoElement))
        {
            var logoUrl = logoElement.ValueKind == JsonValueKind.Null ? null : logoElement.GetString();
            if (!string.IsNullOrWhiteSpace(logoUrl) && !IsValidUrl(logoUrl))
            {
                return GameServiceResult.BadRequest("Invalid logo URL format");
            }
            game.Logo = logoUrl;
        }

        if (gameDto.TryGetProperty("hero", out var heroElement))
        {
            var heroUrl = heroElement.ValueKind == JsonValueKind.Null ? null : heroElement.GetString();
            if (!string.IsNullOrWhiteSpace(heroUrl) && !IsValidUrl(heroUrl))
            {
                return GameServiceResult.BadRequest("Invalid hero URL format");
            }
            game.Hero = heroUrl;
        }

        if (gameDto.TryGetProperty("cover", out var coverElement))
        {
            var coverUrl = coverElement.ValueKind == JsonValueKind.Null ? null : coverElement.GetString();
            if (!string.IsNullOrWhiteSpace(coverUrl) && !IsValidUrl(coverUrl))
            {
                return GameServiceResult.BadRequest("Invalid cover URL format");
            }
            game.Cover = coverUrl;
        }

        if (gameDto.TryGetProperty("isCheaperByKey", out var isCheaperByKeyElement))
        {
            game.IsCheaperByKey = isCheaperByKeyElement.ValueKind == JsonValueKind.Null ? null : isCheaperByKeyElement.GetBoolean();
        }

        if (gameDto.TryGetProperty("favorite", out var favoriteElement))
        {
            game.Favorite = favoriteElement.ValueKind != JsonValueKind.Null && favoriteElement.GetBoolean();
        }

        if (gameDto.TryGetProperty("keyStoreUrl", out var keyStoreUrlElement))
        {
            var keyStoreUrl = keyStoreUrlElement.ValueKind == JsonValueKind.Null ? null : keyStoreUrlElement.GetString();
            if (!string.IsNullOrWhiteSpace(keyStoreUrl) && !IsValidUrl(keyStoreUrl))
            {
                return GameServiceResult.BadRequest("Invalid key store URL format");
            }
            game.KeyStoreUrl = keyStoreUrl;
        }

        if (gameDto.TryGetProperty("steamAppId", out var steamAppIdElement))
        {
            var nextAppId = steamAppIdElement.ValueKind == JsonValueKind.Null ? (int?)null : steamAppIdElement.GetInt32();
            if (nextAppId is <= 0) return GameServiceResult.BadRequest("Steam App ID must be positive or null.");
            if (nextAppId != game.SteamAppId)
            {
                game.SteamPlaytimeForever = null;
                game.SteamPlaytime2Weeks = null;
                game.SteamLastSynced = null;
                game.SteamCompletionPreserved = false;
                game.SteamAchievementsSource = null;
                game.SteamAchievementsSyncedAt = null;
                game.SteamAchievementsLastError = null;
                game.SteamAchievementSchemaVersion = null;
                game.SteamAchievementSchemaHash = null;
            }
            game.SteamAppId = nextAppId;
            if (game.SteamAppId == null)
            {
                game.SteamFinishedSource = string.IsNullOrWhiteSpace(game.Finished) ? null : "manual";
                game.SteamFinishedLastValue = null;
                game.SteamFinishedSyncedAt = null;
                game.SteamFinishedRejectedValue = null;
                game.SteamStartedRejectedValue = null;
            }
        }

        if (gameDto.TryGetProperty("manualPlaytimeMinutes", out var manualPlaytimeElement))
        {
            var manualPlaytime = manualPlaytimeElement.ValueKind == JsonValueKind.Null ? (int?)null : manualPlaytimeElement.GetInt32();
            var validationError = ValidateManualPlaytime(manualPlaytime);
            if (validationError != null)
            {
                return GameServiceResult.BadRequest(validationError);
            }

            game.ManualPlaytimeMinutes = GamePlaytime.NormalizeManual(manualPlaytime);
        }
        if (gameDto.TryGetProperty("manualPlaytimeIsAdditive", out var additiveElement))
        {
            if (additiveElement.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return GameServiceResult.BadRequest("manualPlaytimeIsAdditive must be a boolean.");
            game.ManualPlaytimeIsAdditive = additiveElement.GetBoolean();
        }

        ManualGameCompletion.Apply(game, manualCompletion, legacyCompletion);

        if (gameDto.TryGetProperty("critic", out _) || gameDto.TryGetProperty("story", out _)) game.CalculateScore();

        // The change and its history entry are one operation: a failed history write must not
        // leave a saved game behind an error response. Status and metadata callers own theirs.
        await using var transaction = _context.Database.CurrentTransaction is null ? await _context.Database.BeginTransactionAsync() : null;
        try
        {
            await _context.SaveChangesAsync();
        }
        catch (DbUpdateConcurrencyException)
        {
            if (!GameExists(id, userId))
            {
                return GameServiceResult.NotFoundResult();
            }
            else
            {
                throw;
            }
        }

        await _historyService.RecordUpdatedAsync(
            snapshot, gameDto, userId,
            oldStatusName, newStatusName,
            oldPlatformName, newPlatformName,
            oldPlayedStatusName, newPlayedStatusName);
        if (transaction is not null) await transaction.CommitAsync();

        return GameServiceResult.Ok();
    }

    public async Task<bool> DeleteGameAsync(int id, int userId)
    {
        var game = await _context.Games
            .FirstOrDefaultAsync(g => g.Id == id && g.UserId == userId);

        if (game == null)
            return false;

        await using var transaction = await _context.Database.BeginTransactionAsync();
        await _historyService.RecordDeletedAsync(game, userId);

        _context.Games.Remove(game);
        await _context.SaveChangesAsync();
        await transaction.CommitAsync();

        return true;
    }

    /// <summary>The values as they were, for the history written after the game changes.</summary>
    private static Game HistorySnapshot(Game game) => new()
    {
        Id = game.Id,
        Name = game.Name,
        Developer = game.Developer,
        StatusId = game.StatusId,
        Grade = game.Grade,
        Critic = game.Critic,
        CriticProvider = game.CriticProvider,
        Story = game.Story,
        Completion = game.Completion,
        PlatformId = game.PlatformId,
        Released = game.Released,
        Started = game.Started,
        Finished = game.Finished,
        Comment = game.Comment,
        PlayedStatusId = game.PlayedStatusId,
        Logo = game.Logo,
        Hero = game.Hero,
        Cover = game.Cover,
        IsCheaperByKey = game.IsCheaperByKey,
        KeyStoreUrl = game.KeyStoreUrl,
        Favorite = game.Favorite,
        ManualPlaytimeMinutes = game.ManualPlaytimeMinutes,
        ManualPlaytimeIsAdditive = game.ManualPlaytimeIsAdditive,
        IsManuallyCompleted = game.IsManuallyCompleted
    };

    private static readonly string[] BulkClearable =
        ["platformId", "playedStatusId", "playWithIds", "isCheaperByKey", "grade", "started", "finished", "released", "developer", "comment"];

    /// <summary>The requested values by JSON name; a null value empties the field.</summary>
    private static (Dictionary<string, object?> Values, string? Error) ReadBulkValues(BulkUpdateGameDto bulk)
    {
        var values = new Dictionary<string, object?>();
        void Set(string field, object? value) { if (value is not null) values[field] = value; }

        Set("statusId", bulk.StatusId);
        Set("platformId", bulk.PlatformId);
        Set("playedStatusId", bulk.PlayedStatusId);
        Set("playWithIds", bulk.PlayWithIds?.Distinct().ToArray());
        Set("isCheaperByKey", bulk.IsCheaperByKey);
        Set("favorite", bulk.Favorite);
        Set("grade", bulk.Grade);
        Set("started", bulk.Started);
        Set("finished", bulk.Finished);
        Set("released", bulk.Released);
        Set("developer", bulk.Developer?.Trim());
        Set("manualCompletion", bulk.ManualCompletion);
        Set("comment", bulk.Comment?.Trim());

        if (bulk.Grade is < 0 or > 100) return (values, "Grade must be between 0 and 100.");
        foreach (var (field, date) in new[] { ("started", bulk.Started), ("finished", bulk.Finished), ("released", bulk.Released) })
            if (date is not null && !SteamDateEvidence.TryDay(date, out _)) return (values, $"{field} must be a yyyy-MM-dd date.");
        if (bulk.Developer is not null && bulk.Developer.Trim().Length is 0 or > 150) return (values, "Developer must contain 1 to 150 characters.");
        if (bulk.ManualCompletion is not null && !ManualGameCompletion.IsValid(bulk.ManualCompletion))
            return (values, "manualCompletion must be none, completed or full.");
        if (bulk.Comment is not null && string.IsNullOrWhiteSpace(bulk.Comment)) return (values, "Comment cannot be blank; use clear to empty it.");
        if (bulk.CommentMode is not (null or "replace" or "append")) return (values, "commentMode must be replace or append.");
        if (bulk.PlayWithMode is not (null or "replace" or "add" or "remove")) return (values, "playWithMode must be replace, add or remove.");

        foreach (var field in (bulk.Clear ?? []).Distinct())
        {
            if (!BulkClearable.Contains(field)) return (values, $"{field} cannot be cleared.");
            if (!values.TryAdd(field, null)) return (values, $"{field} cannot be set and cleared at once.");
        }
        return (values, null);
    }

    public async Task<GameServiceResult<BulkUpdateResult>> BulkUpdateGamesAsync(BulkUpdateGameDto bulkUpdate, int userId)
    {
        if (bulkUpdate.GameIds == null || bulkUpdate.GameIds.Length == 0)
        {
            return GameServiceResult<BulkUpdateResult>.BadRequest("No game IDs provided");
        }
        var (values, error) = ReadBulkValues(bulkUpdate);
        if (error is not null) return GameServiceResult<BulkUpdateResult>.BadRequest(error);

        // SQLite's immediate transaction reserves the short write before reading
        // settings. A competing Steam-cache writer must finish first, rather than
        // making a read-then-write upgrade fail halfway through a successful import.
        // Never hold this transaction across Steam/HTTP calls or retry the import.
        await using var transaction = await _context.Database.BeginTransactionAsync();
        if (bulkUpdate.StatusId is { } statusId && !await _context.GameStatuses.AnyAsync(value => value.Id == statusId && value.UserId == userId))
            return GameServiceResult<BulkUpdateResult>.BadRequest("Invalid StatusId for current user");
        if (bulkUpdate.PlatformId is { } platformId && !await _context.GamePlatforms.AnyAsync(value => value.Id == platformId && value.UserId == userId))
            return GameServiceResult<BulkUpdateResult>.BadRequest("Invalid PlatformId for current user");
        if (bulkUpdate.PlayedStatusId is { } playedStatusId && !await _context.GamePlayedStatuses.AnyAsync(value => value.Id == playedStatusId && value.UserId == userId))
            return GameServiceResult<BulkUpdateResult>.BadRequest("Invalid PlayedStatusId for current user");
        var changesPlayWith = values.ContainsKey("playWithIds");
        var playWithIds = values.GetValueOrDefault("playWithIds") as int[] ?? [];
        if (playWithIds.Length > 0 && await _context.GamePlayWiths.CountAsync(value => value.UserId == userId && playWithIds.Contains(value.Id)) != playWithIds.Length)
            return GameServiceResult<BulkUpdateResult>.BadRequest("Invalid PlayWithIds for current user");

        var games = await _context.Games
            .Where(g => bulkUpdate.GameIds.Contains(g.Id) && g.UserId == userId)
            .ToListAsync();

        if (games.Count == 0)
        {
            return GameServiceResult<BulkUpdateResult>.NotFoundResult("No games found with provided IDs");
        }

        var foundIds = games.Select(game => game.Id).ToList();
        var mappings = changesPlayWith
            ? (await _context.GamePlayWithMappings.Where(mapping => foundIds.Contains(mapping.GameId)).ToListAsync()).ToLookup(mapping => mapping.GameId)
            : null;
        var before = games.Select(HistorySnapshot).ToList();

        foreach (var game in games)
        {
            if (bulkUpdate.StatusId is { } status) game.StatusId = status;
            if (values.ContainsKey("platformId")) game.PlatformId = bulkUpdate.PlatformId;
            if (values.ContainsKey("playedStatusId")) game.PlayedStatusId = bulkUpdate.PlayedStatusId;
            if (values.ContainsKey("isCheaperByKey")) game.IsCheaperByKey = bulkUpdate.IsCheaperByKey;
            if (bulkUpdate.Favorite is { } favorite) game.Favorite = favorite;
            if (values.ContainsKey("grade")) game.Grade = bulkUpdate.Grade;
            if (values.ContainsKey("started")) game.Started = bulkUpdate.Started;
            if (values.ContainsKey("released")) game.Released = bulkUpdate.Released;
            if (values.TryGetValue("developer", out var developer)) game.Developer = (string?)developer;
            if (values.TryGetValue("comment", out var comment)) game.Comment = BulkComment(game.Comment, (string?)comment, bulkUpdate.CommentMode);
            if (values.ContainsKey("finished") && game.Finished != bulkUpdate.Finished)
            {
                // A date chosen here belongs to the person, as in the single editor.
                game.SteamFinishedSource = bulkUpdate.Finished is null ? null : "manual";
                game.Finished = bulkUpdate.Finished;
            }
            ManualGameCompletion.Apply(game, bulkUpdate.ManualCompletion, null);
            if (mappings is not null) ApplyBulkPlayWith(game, mappings[game.Id].ToList(), playWithIds, bulkUpdate.PlayWithMode);
        }

        if (_context.ChangeTracker.HasChanges()) await _context.SaveChangesAsync();
        await _historyService.RecordBulkUpdatedAsync(before, JsonSerializer.SerializeToElement(values), userId,
            values.ContainsKey("comment") ? games.ToDictionary(game => game.Id, game => game.Comment) : null);
        await transaction.CommitAsync();

        return GameServiceResult<BulkUpdateResult>.Ok(new BulkUpdateResult
        {
            // A no-op settings replay is still acknowledged for its row receipt,
            // but must not emit a fake edit timestamp or another database write.
            UpdatedCount = values.Count > 0 ? games.Count : 0,
            TotalRequested = bulkUpdate.GameIds.Length
        });
    }

    /// <summary>Appending a text that is already at the end changes nothing, so a repeated save does not write it twice.</summary>
    private static string? BulkComment(string? current, string? text, string? mode)
    {
        if (mode != "append" || text is null || string.IsNullOrWhiteSpace(current)) return text;
        var existing = current.TrimEnd();
        return existing == text || existing.EndsWith("\n" + text, StringComparison.Ordinal) ? current : $"{existing}\n{text}";
    }

    private void ApplyBulkPlayWith(Game game, List<GamePlayWithMapping> current, int[] chosen, string? mode)
    {
        var currentIds = current.Select(mapping => mapping.PlayWithId).ToHashSet();
        var removed = current.Where(mapping => mode switch
        {
            "add" => false,
            "remove" => chosen.Contains(mapping.PlayWithId),
            _ => !chosen.Contains(mapping.PlayWithId)
        }).ToList();
        var added = mode == "remove" ? [] : chosen.Where(id => !currentIds.Contains(id)).ToList();
        if (removed.Count == 0 && added.Count == 0) return;

        _context.GamePlayWithMappings.RemoveRange(removed);
        _context.GamePlayWithMappings.AddRange(added.Select(id => new GamePlayWithMapping { GameId = game.Id, PlayWithId = id }));
        // Relationship-only changes are still real game edits.
        game.UpdatedAt = DateTime.UtcNow;
        game.ModifiedSinceExport = true;
    }

    private IQueryable<Game> ApplyTraditionalFilters(IQueryable<Game> query, GameQueryParameters parameters, int userId)
    {
        var includeReplayDates = parameters.IncludeReplayDates != false;

        if (parameters.NameSearch is not null)
        {
            var json = NameSearchMatching.Serialize(parameters.NameSearch);
            query = parameters.SearchMetadata
                ? query.Where(game => NameSearchMatching.SqlSearch(game.Name + " · " + (game.Comment ?? "") + " · " + (game.Developer ?? ""), json))
                : query.Where(game => NameSearchMatching.SqlSearch(game.Name, json));
        }
        else if (!string.IsNullOrWhiteSpace(parameters.Search))
        {
            var json = NameSearchMatching.Serialize(new NameSearchDto { IncludeTerms = [parameters.Search] });
            query = query.Where(game => NameSearchMatching.SqlSearch(game.Name + " · " + (game.Comment ?? "") + " · " + (game.Developer ?? ""), json));
        }

        if (parameters.StatusId.HasValue)
        {
            query = query.Where(g => g.StatusId == parameters.StatusId.Value);
        }

        if (parameters.ExcludeStatusIds?.Length > 0)
        {
            query = query.Where(g => !parameters.ExcludeStatusIds.Contains(g.StatusId));
        }

        if (parameters.PlatformId.HasValue)
        {
            query = query.Where(g => g.PlatformId == parameters.PlatformId.Value);
        }

        if (parameters.PlayWithId.HasValue)
        {
            query = query.Where(g => g.GamePlayWiths.Any(gpw => gpw.PlayWithId == parameters.PlayWithId.Value));
        }

        if (parameters.PlayedStatusId.HasValue)
        {
            query = query.Where(g => g.PlayedStatusId == parameters.PlayedStatusId.Value);
        }

        if (parameters.MinGrade.HasValue)
        {
            query = query.Where(g => g.Grade >= parameters.MinGrade.Value);
        }

        if (parameters.MaxGrade.HasValue)
        {
            query = query.Where(g => g.Grade <= parameters.MaxGrade.Value);
        }

        if (!string.IsNullOrEmpty(parameters.Released))
        {
            query = includeReplayDates
                ? query.Where(g =>
                    (g.Released != null && g.Released.Contains(parameters.Released)) ||
                    g.GameReplays.Any(r => r.Released != null && r.Released.Contains(parameters.Released)))
                : query.Where(g => g.Released != null && g.Released.Contains(parameters.Released));
        }

        if (parameters.ReleasedYear.HasValue)
        {
            var yearPrefix = parameters.ReleasedYear.Value.ToString();
            query = includeReplayDates
                ? query.Where(g =>
                    (g.Released != null && g.Released.StartsWith(yearPrefix)) ||
                    g.GameReplays.Any(r => r.Released != null && r.Released.StartsWith(yearPrefix)))
                : query.Where(g => g.Released != null && g.Released.StartsWith(yearPrefix));
        }

        if (!string.IsNullOrEmpty(parameters.Started))
        {
            query = includeReplayDates
                ? query.Where(g =>
                    (g.Started != null && g.Started.Contains(parameters.Started)) ||
                    g.GameReplays.Any(r => r.Started != null && r.Started.Contains(parameters.Started)))
                : query.Where(g => g.Started != null && g.Started.Contains(parameters.Started));
        }

        if (parameters.StartedYear.HasValue)
        {
            var yearPrefix = parameters.StartedYear.Value.ToString();
            query = includeReplayDates
                ? query.Where(g =>
                    (g.Started != null && g.Started.StartsWith(yearPrefix)) ||
                    g.GameReplays.Any(r => r.Started != null && r.Started.StartsWith(yearPrefix)))
                : query.Where(g => g.Started != null && g.Started.StartsWith(yearPrefix));
        }

        if (!string.IsNullOrEmpty(parameters.Finished))
        {
            query = includeReplayDates
                ? query.Where(g =>
                    (g.Finished != null && g.Finished.Contains(parameters.Finished)) ||
                    g.GameReplays.Any(r => r.Finished != null && r.Finished.Contains(parameters.Finished)))
                : query.Where(g => g.Finished != null && g.Finished.Contains(parameters.Finished));
        }

        if (parameters.FinishedYear.HasValue)
        {
            var yearPrefix = parameters.FinishedYear.Value.ToString();
            query = includeReplayDates
                ? query.Where(g =>
                    (g.Finished != null && g.Finished.StartsWith(yearPrefix)) ||
                    g.GameReplays.Any(r => r.Finished != null && r.Finished.StartsWith(yearPrefix)))
                : query.Where(g => g.Finished != null && g.Finished.StartsWith(yearPrefix));
        }

        if (parameters.IsCheaperByKey.HasValue)
        {
            query = query.Where(g => g.IsCheaperByKey == parameters.IsCheaperByKey.Value);
        }

        if (parameters.MaxStory.HasValue) query = query.Where(game => game.Story.HasValue && game.Story <= parameters.MaxStory.Value);

        if (parameters.Favorite.HasValue)
        {
            query = query.Where(g => g.Favorite == parameters.Favorite.Value);
        }

        if (parameters.ShowIncomplete == true)
        {
            query = query.Where(g =>
                g.Status != null && g.Status.StatusType == SpecialStatusType.NotFulfilled ||
                string.IsNullOrEmpty(g.Hero) ||
                string.IsNullOrEmpty(g.Logo) ||
                g.PlatformId == null
            );
        }

        if (!string.IsNullOrEmpty(parameters.CriticProvider))
        {
            query = query.Where(g =>
                parameters.CriticProvider.Equals("Default", StringComparison.OrdinalIgnoreCase)
                    ? g.CriticProvider == null
                    : g.CriticProvider == parameters.CriticProvider
            );
        }

        if (parameters.HasReplays.HasValue)
        {
            query = parameters.HasReplays.Value
                ? query.Where(g => g.GameReplays.Any())
                : query.Where(g => !g.GameReplays.Any());
        }

        if (parameters.HasSteamApp.HasValue)
        {
            query = parameters.HasSteamApp.Value
                ? query.Where(g => g.SteamAppId.HasValue)
                : query.Where(g => !g.SteamAppId.HasValue);
        }

        if (!string.IsNullOrWhiteSpace(parameters.MissingDuration))
        {
            query = parameters.MissingDuration.ToLowerInvariant() switch
            {
                "story" => query.Where(g => !g.Story.HasValue || g.Story <= 0),
                "completion" => query.Where(g => !g.Completion.HasValue || g.Completion <= 0),
                "both" => query.Where(g => (!g.Story.HasValue || g.Story <= 0) && (!g.Completion.HasValue || g.Completion <= 0)),
                "any" => query.Where(g => (!g.Story.HasValue || g.Story <= 0) || (!g.Completion.HasValue || g.Completion <= 0)),
                _ => query
            };
        }

        var hasReplayFilter =
            !string.IsNullOrEmpty(parameters.ReplayStartedFrom) ||
            !string.IsNullOrEmpty(parameters.ReplayStartedTo) ||
            !string.IsNullOrEmpty(parameters.ReplayFinishedFrom) ||
            !string.IsNullOrEmpty(parameters.ReplayFinishedTo) ||
            parameters.ReplayTypeId.HasValue ||
            parameters.ReplayGradeMin.HasValue ||
            parameters.ReplayGradeMax.HasValue;

        if (hasReplayFilter)
        {
            var matchAll = string.Equals(parameters.ReplayMatchMode, "all", StringComparison.OrdinalIgnoreCase);

            if (matchAll)
            {
                query = query.Where(g => g.GameReplays.Any() && g.GameReplays.All(r =>
                    (string.IsNullOrEmpty(parameters.ReplayStartedFrom) || string.Compare(r.Started, parameters.ReplayStartedFrom) >= 0) &&
                    (string.IsNullOrEmpty(parameters.ReplayStartedTo) || string.Compare(r.Started, parameters.ReplayStartedTo) <= 0) &&
                    (string.IsNullOrEmpty(parameters.ReplayFinishedFrom) || string.Compare(r.Finished, parameters.ReplayFinishedFrom) >= 0) &&
                    (string.IsNullOrEmpty(parameters.ReplayFinishedTo) || string.Compare(r.Finished, parameters.ReplayFinishedTo) <= 0) &&
                    (!parameters.ReplayTypeId.HasValue || r.ReplayTypeId == parameters.ReplayTypeId.Value) &&
                    (!parameters.ReplayGradeMin.HasValue || (r.Grade.HasValue && r.Grade >= parameters.ReplayGradeMin.Value)) &&
                    (!parameters.ReplayGradeMax.HasValue || (r.Grade.HasValue && r.Grade <= parameters.ReplayGradeMax.Value))
                ));
            }
            else
            {
                query = query.Where(g => g.GameReplays.Any(r =>
                    (string.IsNullOrEmpty(parameters.ReplayStartedFrom) || string.Compare(r.Started, parameters.ReplayStartedFrom) >= 0) &&
                    (string.IsNullOrEmpty(parameters.ReplayStartedTo) || string.Compare(r.Started, parameters.ReplayStartedTo) <= 0) &&
                    (string.IsNullOrEmpty(parameters.ReplayFinishedFrom) || string.Compare(r.Finished, parameters.ReplayFinishedFrom) >= 0) &&
                    (string.IsNullOrEmpty(parameters.ReplayFinishedTo) || string.Compare(r.Finished, parameters.ReplayFinishedTo) <= 0) &&
                    (!parameters.ReplayTypeId.HasValue || r.ReplayTypeId == parameters.ReplayTypeId.Value) &&
                    (!parameters.ReplayGradeMin.HasValue || (r.Grade.HasValue && r.Grade >= parameters.ReplayGradeMin.Value)) &&
                    (!parameters.ReplayGradeMax.HasValue || (r.Grade.HasValue && r.Grade <= parameters.ReplayGradeMax.Value))
                ));
            }
        }

        return query;
    }

    private IQueryable<Game> ApplyTraditionalSorting(IQueryable<Game> query, GameQueryParameters parameters)
    {
        if (!string.IsNullOrEmpty(parameters.SortBy))
        {
            query = parameters.SortBy.ToLower() switch
            {
                "name" => parameters.SortDescending ? query.OrderByDescending(g => EF.Functions.Collate(g.Name, "NOCASE")) : query.OrderBy(g => EF.Functions.Collate(g.Name, "NOCASE")),
                "grade" => parameters.SortDescending ? query.OrderByDescending(g => g.Grade).ThenBy(g => EF.Functions.Collate(g.Name, "NOCASE")) : query.OrderBy(g => g.Grade).ThenBy(g => EF.Functions.Collate(g.Name, "NOCASE")),
                "critic" => parameters.SortDescending ? query.OrderByDescending(g => g.Critic).ThenBy(g => EF.Functions.Collate(g.Name, "NOCASE")) : query.OrderBy(g => g.Critic).ThenBy(g => EF.Functions.Collate(g.Name, "NOCASE")),
                "story" => parameters.SortDescending ? query.OrderByDescending(g => g.Story).ThenBy(g => EF.Functions.Collate(g.Name, "NOCASE")) : query.OrderBy(g => g.Story).ThenBy(g => EF.Functions.Collate(g.Name, "NOCASE")),
                "storyduration" => parameters.SortDescending ? query.OrderByDescending(g => (double?)g.Story).ThenBy(g => EF.Functions.Collate(g.Name, "NOCASE")) : query.OrderBy(g => (double?)g.Story).ThenBy(g => EF.Functions.Collate(g.Name, "NOCASE")),
                "completion" => parameters.SortDescending ? query.OrderByDescending(g => g.Completion).ThenBy(g => EF.Functions.Collate(g.Name, "NOCASE")) : query.OrderBy(g => g.Completion).ThenBy(g => EF.Functions.Collate(g.Name, "NOCASE")),
                "completionduration" => parameters.SortDescending ? query.OrderByDescending(g => (double?)g.Completion).ThenBy(g => EF.Functions.Collate(g.Name, "NOCASE")) : query.OrderBy(g => (double?)g.Completion).ThenBy(g => EF.Functions.Collate(g.Name, "NOCASE")),
                "status" => parameters.SortDescending ? query.OrderByDescending(g => g.Status.SortOrder).ThenByDescending(g => EF.Functions.Collate(g.Name, "NOCASE")) : query.OrderBy(g => g.Status.SortOrder).ThenBy(g => EF.Functions.Collate(g.Name, "NOCASE")),
                "platform" => OrderByPlatform(query, parameters.SortDescending),
                "playedstatus" or "playstatus" => OrderByPlayedStatus(query, parameters.SortDescending),
                "comment" => OrderByComment(query, parameters.SortDescending),
                "playwith" => OrderByPlayWith(query, parameters.SortDescending),
                "favorite" or "favourite" => parameters.SortDescending ? query.OrderByDescending(g => g.Favorite).ThenBy(g => EF.Functions.Collate(g.Name, "NOCASE")) : query.OrderBy(g => g.Favorite).ThenBy(g => EF.Functions.Collate(g.Name, "NOCASE")),
                "score" => parameters.SortDescending ? query.OrderByDescending(g => (double?)g.Score).ThenBy(g => EF.Functions.Collate(g.Name, "NOCASE")) : query.OrderBy(g => (double?)g.Score).ThenBy(g => EF.Functions.Collate(g.Name, "NOCASE")),
                "released" => parameters.SortDescending ? query.OrderByDescending(g => g.Released).ThenBy(g => EF.Functions.Collate(g.Name, "NOCASE")) : query.OrderBy(g => g.Released).ThenBy(g => EF.Functions.Collate(g.Name, "NOCASE")),
                "started" => parameters.SortDescending ? query.OrderByDescending(g => g.Started).ThenBy(g => EF.Functions.Collate(g.Name, "NOCASE")) : query.OrderBy(g => g.Started).ThenBy(g => EF.Functions.Collate(g.Name, "NOCASE")),
                "finished" => parameters.SortDescending ? query.OrderByDescending(g => g.Finished).ThenBy(g => EF.Functions.Collate(g.Name, "NOCASE")) : query.OrderBy(g => g.Finished).ThenBy(g => EF.Functions.Collate(g.Name, "NOCASE")),
                "createdat" or "created" => parameters.SortDescending ? query.OrderByDescending(g => g.CreatedAt).ThenBy(g => EF.Functions.Collate(g.Name, "NOCASE")) : query.OrderBy(g => g.CreatedAt).ThenBy(g => EF.Functions.Collate(g.Name, "NOCASE")),
                "updatedat" or "updated" or "lastedited" => parameters.SortDescending ? query.OrderByDescending(g => g.UpdatedAt).ThenBy(g => EF.Functions.Collate(g.Name, "NOCASE")) : query.OrderBy(g => g.UpdatedAt).ThenBy(g => EF.Functions.Collate(g.Name, "NOCASE")),
                "steamplaytime" or "steamplaytimeforever" or "steamhours" => parameters.SortDescending ? query.OrderByDescending(GamePlaytime.EffectiveExpression).ThenBy(g => EF.Functions.Collate(g.Name, "NOCASE")) : query.OrderBy(GamePlaytime.EffectiveExpression).ThenBy(g => EF.Functions.Collate(g.Name, "NOCASE")),
                "creation" or "id" => parameters.SortDescending ? query.OrderByDescending(g => g.Id) : query.OrderBy(g => g.Id),
                _ => query.OrderBy(g => g.Status.SortOrder).ThenBy(g => EF.Functions.Collate(g.Status.Name, "NOCASE")).ThenBy(g => EF.Functions.Collate(g.Name, "NOCASE"))
            };
        }
        else
        {
            query = query.OrderBy(g => g.Status.SortOrder).ThenBy(g => EF.Functions.Collate(g.Status.Name, "NOCASE")).ThenBy(g => EF.Functions.Collate(g.Name, "NOCASE"));
        }

        return query;
    }

    private static IOrderedQueryable<Game> OrderByPlatform(IQueryable<Game> query, bool descending)
    {
        return descending
            ? query.OrderByDescending(g => EF.Functions.Collate(g.Platform != null ? g.Platform.Name : string.Empty, "NOCASE"))
                .ThenBy(g => EF.Functions.Collate(g.Name, "NOCASE"))
            : query.OrderBy(g => EF.Functions.Collate(g.Platform != null ? g.Platform.Name : string.Empty, "NOCASE"))
                .ThenBy(g => EF.Functions.Collate(g.Name, "NOCASE"));
    }

    private static IOrderedQueryable<Game> OrderByPlayedStatus(IQueryable<Game> query, bool descending)
    {
        return descending
            ? query.OrderByDescending(g => EF.Functions.Collate(g.PlayedStatus != null ? g.PlayedStatus.Name : string.Empty, "NOCASE"))
                .ThenBy(g => EF.Functions.Collate(g.Name, "NOCASE"))
            : query.OrderBy(g => EF.Functions.Collate(g.PlayedStatus != null ? g.PlayedStatus.Name : string.Empty, "NOCASE"))
                .ThenBy(g => EF.Functions.Collate(g.Name, "NOCASE"));
    }

    private static IOrderedQueryable<Game> OrderByComment(IQueryable<Game> query, bool descending)
    {
        return descending
            ? query.OrderByDescending(g => EF.Functions.Collate(g.Comment ?? string.Empty, "NOCASE"))
                .ThenBy(g => EF.Functions.Collate(g.Name, "NOCASE"))
            : query.OrderBy(g => EF.Functions.Collate(g.Comment ?? string.Empty, "NOCASE"))
                .ThenBy(g => EF.Functions.Collate(g.Name, "NOCASE"));
    }

    private static IOrderedQueryable<Game> OrderByPlayWith(IQueryable<Game> query, bool descending)
    {
        return descending
            ? query.OrderByDescending(g => g.GamePlayWiths
                    .OrderBy(gpw => gpw.PlayWith.SortOrder)
                    .ThenBy(gpw => EF.Functions.Collate(gpw.PlayWith.Name, "NOCASE"))
                    .Select(gpw => EF.Functions.Collate(gpw.PlayWith.Name, "NOCASE"))
                    .FirstOrDefault() ?? string.Empty)
                .ThenBy(g => EF.Functions.Collate(g.Name, "NOCASE"))
            : query.OrderBy(g => g.GamePlayWiths
                    .OrderBy(gpw => gpw.PlayWith.SortOrder)
                    .ThenBy(gpw => EF.Functions.Collate(gpw.PlayWith.Name, "NOCASE"))
                    .Select(gpw => EF.Functions.Collate(gpw.PlayWith.Name, "NOCASE"))
                    .FirstOrDefault() ?? string.Empty)
                .ThenBy(g => EF.Functions.Collate(g.Name, "NOCASE"));
    }

    private bool GameExists(int id, int userId)
    {
        return _context.Games.Any(e => e.Id == id && e.UserId == userId);
    }

    private static bool IsValidUrl(string url)
    {
        if (string.IsNullOrWhiteSpace(url))
            return false;

        if (!Uri.TryCreate(url, UriKind.Absolute, out var uriResult))
            return false;

        return uriResult.Scheme == Uri.UriSchemeHttp || uriResult.Scheme == Uri.UriSchemeHttps;
    }

    private static string? ValidateManualPlaytime(int? minutes)
    {
        if (!minutes.HasValue)
        {
            return null;
        }

        if (minutes.Value < 0)
        {
            return "Manual playtime cannot be negative";
        }

        if (minutes.Value > MaxManualPlaytimeMinutes)
        {
            return "Manual playtime is too large";
        }

        return null;
    }

    private static string RemoveDiacritics(string text)
    {
        if (string.IsNullOrEmpty(text))
            return text;

        var normalizedString = text.Normalize(System.Text.NormalizationForm.FormD);
        var stringBuilder = new System.Text.StringBuilder();

        foreach (var c in normalizedString)
        {
            var unicodeCategory = System.Globalization.CharUnicodeInfo.GetUnicodeCategory(c);
            if (unicodeCategory != System.Globalization.UnicodeCategory.NonSpacingMark)
            {
                stringBuilder.Append(c);
            }
        }

        return stringBuilder.ToString().Normalize(System.Text.NormalizationForm.FormC);
    }
}
