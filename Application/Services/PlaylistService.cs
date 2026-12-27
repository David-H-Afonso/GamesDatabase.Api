using GamesDatabase.Api.Application.Interfaces;
using GamesDatabase.Api.Application.Mapping;
using GamesDatabase.Api.Contracts;
using GamesDatabase.Api.Domain.Entities;
using GamesDatabase.Api.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using System.Text.Json;
using GamesDatabase.Api.Application.Services.Steam;
using GamesDatabase.Api.Common;
using System.Text.RegularExpressions;

namespace GamesDatabase.Api.Application.Services;

public sealed class PlaylistService(GamesDbContext context, IGameService gameService, IViewFilterService viewFilters, TimeProvider? timeProvider = null) : IPlaylistService
{
    public async Task<IEnumerable<PlaylistGroupDto>> GetGroupsAsync(int userId) => await context.Set<PlaylistGroup>()
        .Where(group => group.UserId == userId).OrderBy(group => group.SortOrder).ThenBy(group => group.Id)
        .Select(group => new PlaylistGroupDto(group.Id, group.Name, group.SortOrder, group.Color)).ToListAsync();

    public async Task<CatalogServiceResult<PlaylistGroupDto>> SaveGroupAsync(int? id, PlaylistGroupSaveDto dto, int userId)
    {
        var name = dto.Name.Trim();
        if (name.Length == 0 || name.Length > 150) return CatalogServiceResult<PlaylistGroupDto>.BadRequest("El nombre del grupo debe tener entre 1 y 150 caracteres.");
        if (dto.Color is { } color && !Regex.IsMatch(color, "\\A#[0-9a-fA-F]{6}\\z"))
            return CatalogServiceResult<PlaylistGroupDto>.BadRequest("El color debe estar en formato #RRGGBB.");
        if (await context.Set<PlaylistGroup>().AnyAsync(group => group.UserId == userId && group.Id != id && group.Name.ToLower() == name.ToLower()))
            return CatalogServiceResult<PlaylistGroupDto>.ConflictResult("Ya existe un grupo con ese nombre.");
        var group = id.HasValue ? await context.Set<PlaylistGroup>().FirstOrDefaultAsync(group => group.Id == id && group.UserId == userId) : null;
        if (id.HasValue && group is null) return CatalogServiceResult<PlaylistGroupDto>.NotFoundResult("Grupo no encontrado.");
        if (group is null)
        {
            group = new PlaylistGroup { UserId = userId, SortOrder = Math.Max(0, await context.Set<PlaylistGroup>().Where(group => group.UserId == userId).MaxAsync(group => (int?)group.SortOrder) ?? 0) + 1 };
            context.Add(group);
        }
        group.Name = name;
        if (dto.ColorSpecified) group.Color = dto.Color?.ToUpperInvariant();
        await context.SaveChangesAsync();
        return CatalogServiceResult<PlaylistGroupDto>.Ok(new(group.Id, group.Name, group.SortOrder, group.Color));
    }

    public async Task<CatalogServiceResult> DeleteGroupAsync(int id, int userId)
    {
        var group = await context.Set<PlaylistGroup>().FirstOrDefaultAsync(group => group.Id == id && group.UserId == userId);
        if (group is null) return CatalogServiceResult.NotFoundResult("Grupo no encontrado.");
        var members = await context.Playlists.Where(playlist => playlist.UserId == userId && playlist.GroupId == id).ToListAsync();
        foreach (var playlist in members) playlist.GroupId = null;
        context.Remove(group);
        await context.SaveChangesAsync();
        return CatalogServiceResult.Ok();
    }

    public async Task<CatalogServiceResult> ReorderGroupsAsync(ReorderPlaylistsDto dto, int userId)
    {
        var groups = await context.Set<PlaylistGroup>().Where(group => group.UserId == userId).ToListAsync();
        var includesUngrouped = dto.OrderedIds.Contains(0);
        var expectedCount = groups.Count + (includesUngrouped ? 1 : 0);
        if (dto.OrderedIds.Count != expectedCount || dto.OrderedIds.Distinct().Count() != expectedCount || groups.Any(group => !dto.OrderedIds.Contains(group.Id)) || dto.OrderedIds.Any(id => id != 0 && groups.All(group => group.Id != id)))
            return CatalogServiceResult.BadRequest("El orden debe contener todos tus grupos una sola vez.");
        // Zero is the virtual ungrouped section. Negative/positive positions
        // persist folders before/after it even while that section is empty.
        var origin = includesUngrouped ? dto.OrderedIds.IndexOf(0) : -1;
        foreach (var group in groups) group.SortOrder = dto.OrderedIds.IndexOf(group.Id) - origin;
        await context.SaveChangesAsync();
        return CatalogServiceResult.Ok();
    }

    public async Task<CatalogServiceResult> MovePlaylistAsync(int id, PlaylistMoveDto dto, int userId)
    {
        var playlists = await context.Playlists.Where(playlist => playlist.UserId == userId).ToListAsync();
        var playlist = playlists.FirstOrDefault(playlist => playlist.Id == id);
        if (playlist is null) return CatalogServiceResult.NotFoundResult("Playlist no encontrada.");
        if (dto.GroupId.HasValue && !await context.Set<PlaylistGroup>().AnyAsync(group => group.Id == dto.GroupId && group.UserId == userId))
            return CatalogServiceResult.NotFoundResult("Grupo no encontrado.");
        if (dto.OrderedIds.Count > 0 && (dto.OrderedIds.Distinct().Count() != playlists.Count || dto.OrderedIds.Count != playlists.Count || playlists.Any(playlist => !dto.OrderedIds.Contains(playlist.Id))))
            return CatalogServiceResult.BadRequest("El orden debe contener todas tus playlists una sola vez.");
        playlist.GroupId = dto.GroupId;
        if (dto.OrderedIds.Count > 0) foreach (var member in playlists) member.SortOrder = dto.OrderedIds.IndexOf(member.Id) + 1;
        await context.SaveChangesAsync();
        return CatalogServiceResult.Ok();
    }
    public async Task<IEnumerable<PlaylistSummaryDto>> GetPlaylistsAsync(int userId)
    {
        var playlists = await context.Playlists.AsNoTracking()
            .Where(playlist => playlist.UserId == userId)
            .OrderBy(playlist => playlist.SortOrder)
            .ThenBy(playlist => playlist.Name)
            .ThenBy(playlist => playlist.Id)
            .ToListAsync();
        var manual = (await context.PlaylistItems.AsNoTracking()
            .Where(item => item.Playlist.UserId == userId && !item.Playlist.IsAutomatic)
            .OrderBy(item => item.PlaylistId).ThenBy(item => item.Id)
            .Select(item => new { item.PlaylistId, item.Position, item.Game.Hero, item.Game.Cover, item.Game.Logo })
            .ToListAsync()).ToLookup(item => item.PlaylistId);
        foreach (var playlist in playlists)
        {
            playlist.Items = playlist.IsAutomatic
                ? (await RankAutomaticAsync(playlist, userId))
                    .Select((game, position) => SummaryItem(position, game.Hero, game.Cover, game.Logo)).ToList()
                : manual[playlist.Id].Select(item => SummaryItem(item.Position, item.Hero, item.Cover, item.Logo)).ToList();
        }
        return playlists.Select(playlist => playlist.ToSummaryDto()).ToList();
    }

    private static PlaylistItem SummaryItem(int position, string? hero, string? cover, string? logo) =>
        new() { Position = position, Game = new Game { Hero = hero, Cover = cover, Logo = logo } };

    public async Task<PlaylistDto?> GetPlaylistByIdAsync(int id, int userId)
    {
        var playlist = await PlaylistQuery().FirstOrDefaultAsync(item => item.Id == id && item.UserId == userId);
        if (playlist is not null)
        {
            await HydrateAutomaticItemsAsync(playlist, userId);
            if (!playlist.IsAutomatic) await context.AttachPlatformsAsync(playlist.Items.Select(item => item.Game).ToList());
        }
        var dto = playlist?.ToDto();
        if (dto is not null) await FillSteamAchievementStatsAsync(dto, userId);
        return dto;
    }

    public async Task<(string Name, int Total, List<GameDto> Games)?> GetHomePreviewAsync(int id, int userId, int previewCount)
    {
        var playlist = await context.Playlists.AsNoTracking()
            .Where(item => item.Id == id && item.UserId == userId)
            .Select(item => new { item.Name, item.IsAutomatic })
            .SingleOrDefaultAsync();
        if (playlist is null) return null;

        if (playlist.IsAutomatic)
        {
            var automatic = await context.Playlists.AsNoTracking().SingleOrDefaultAsync(item => item.Id == id && item.UserId == userId);
            if (automatic is null) return null;
            var ranked = await RankAutomaticAsync(automatic, userId);
            var preview = (await LoadGamesAsync(ranked.Take(previewCount).Select(game => game.Id), userId)).Select(game => game.ToDto()).ToList();
            await SteamAchievementProgress.FillGamesAsync(context, preview, userId);
            return (automatic.Name, ranked.Count, preview);
        }

        var items = context.PlaylistItems.AsNoTracking().Where(item => item.PlaylistId == id && item.Playlist.UserId == userId);
        var total = await items.CountAsync();
        var selected = await items.OrderBy(item => item.Position).Take(previewCount)
            .Include(item => item.Game).ThenInclude(game => game.Status)
            .Include(item => item.Game).ThenInclude(game => game.PlayedStatus)
            .Include(item => item.Game).ThenInclude(game => game.GamePlayWiths).ThenInclude(mapping => mapping.PlayWith)
            .AsSplitQuery().ToListAsync();
        await context.AttachPlatformsAsync(selected.Select(item => item.Game).ToList());
        var games = selected.Select(item => item.Game.ToDto()).ToList();
        await SteamAchievementProgress.FillGamesAsync(context, games, userId);
        return (playlist.Name, total, games);
    }

    public async Task<CatalogServiceResult<PlaylistDto>> CreatePlaylistAsync(PlaylistCreateDto dto, int userId)
    {
        if (dto.IsAutomatic && ValidateRules(dto.Rules ?? new()) is { } ruleError) return CatalogServiceResult<PlaylistDto>.BadRequest(ruleError);
        var name = dto.Name.Trim();
        if (dto.MaxLength is <= 0) return CatalogServiceResult<PlaylistDto>.BadRequest("MaxLength debe ser mayor que cero o null.");
        if (name.Length == 0) return CatalogServiceResult<PlaylistDto>.BadRequest("El nombre de la playlist es obligatorio.");
        if (await context.Playlists.AnyAsync(item => item.UserId == userId && item.Name == name))
            return CatalogServiceResult<PlaylistDto>.ConflictResult($"Ya existe una playlist con el nombre '{name}'.");

        var maxOrder = await context.Playlists.Where(item => item.UserId == userId).MaxAsync(item => (int?)item.SortOrder) ?? 0;
        var playlist = new Playlist
        {
            UserId = userId,
            Name = name,
            MaxLength = dto.MaxLength,
            Description = dto.Description,
            HeroUrl = dto.HeroUrl,
            CoverUrl = dto.CoverUrl,
            LogoUrl = dto.LogoUrl,
            SortOrder = maxOrder + 1,
            IsAutomatic = dto.IsAutomatic,
            RulesJson = dto.IsAutomatic ? JsonSerializer.Serialize(dto.Rules ?? new PlaylistRulesDto()) : null
        };
        context.Playlists.Add(playlist);
        await context.SaveChangesAsync();
        return CatalogServiceResult<PlaylistDto>.Ok((await GetPlaylistByIdAsync(playlist.Id, userId))!);
    }

    public async Task<CatalogServiceResult<PlaylistDto>> DuplicatePlaylistAsync(int id, PlaylistDuplicateDto dto, int userId)
    {
        var name = dto.Name.Trim();
        if (name.Length is 0 or > 150) return CatalogServiceResult<PlaylistDto>.BadRequest("El nombre de la playlist debe tener entre 1 y 150 caracteres.");

        await using var transaction = await context.Database.BeginTransactionAsync();
        var source = await context.Playlists.AsNoTracking()
            .Include(list => list.Items.Where(item => item.Game.UserId == userId))
            .SingleOrDefaultAsync(list => list.Id == id && list.UserId == userId);
        if (source is null) return CatalogServiceResult<PlaylistDto>.NotFoundResult("Playlist no encontrada.");
        if (await context.Playlists.AnyAsync(list => list.UserId == userId && list.Name == name))
            return CatalogServiceResult<PlaylistDto>.ConflictResult("Ya existe una playlist con ese nombre.");

        var groupId = source.GroupId;
        if (groupId.HasValue && !await context.Set<PlaylistGroup>().AnyAsync(group => group.Id == groupId && group.UserId == userId)) groupId = null;
        var sortOrder = await context.Playlists.Where(list => list.UserId == userId).MaxAsync(list => (int?)list.SortOrder) ?? 0;
        var copy = new Playlist
        {
            Name = name,
            UserId = userId,
            GroupId = groupId,
            SortOrder = sortOrder + 1,
            Description = source.Description,
            MaxLength = source.MaxLength,
            IsAutomatic = source.IsAutomatic,
            RulesJson = source.RulesJson,
            HeroUrl = source.HeroUrl,
            CoverUrl = source.CoverUrl,
            LogoUrl = source.LogoUrl,
            Items = source.IsAutomatic ? [] : source.Items.OrderBy(item => item.Position).ThenBy(item => item.Id)
                .Select((item, position) => new PlaylistItem { GameId = item.GameId, Position = position }).ToList()
        };
        context.Playlists.Add(copy);
        await context.SaveChangesAsync();
        await transaction.CommitAsync();
        return CatalogServiceResult<PlaylistDto>.Ok((await GetPlaylistByIdAsync(copy.Id, userId))!);
    }

    public async Task<CatalogServiceResult<PlaylistDto>> UpdatePlaylistAsync(int id, PlaylistUpdateDto dto, int userId)
    {
        if (dto.Rules is not null && ValidateRules(dto.Rules) is { } ruleError) return CatalogServiceResult<PlaylistDto>.BadRequest(ruleError);
        var playlist = await context.Playlists.FirstOrDefaultAsync(item => item.Id == id && item.UserId == userId);
        if (playlist is null) return CatalogServiceResult<PlaylistDto>.NotFoundResult("Playlist no encontrada.");

        if (dto.MaxLengthSpecified)
        {
            if (dto.MaxLength is <= 0) return CatalogServiceResult<PlaylistDto>.BadRequest("MaxLength debe ser mayor que cero o null.");
            playlist.MaxLength = dto.MaxLength;
        }
        if (dto.Name is not null)
        {
            var name = dto.Name.Trim();
            if (name.Length == 0) return CatalogServiceResult<PlaylistDto>.BadRequest("El nombre de la playlist es obligatorio.");
            if (await context.Playlists.AnyAsync(item => item.UserId == userId && item.Id != id && item.Name == name))
                return CatalogServiceResult<PlaylistDto>.ConflictResult($"Ya existe una playlist con el nombre '{name}'.");
            playlist.Name = name;
        }

        playlist.Description = dto.Description;
        playlist.HeroUrl = dto.HeroUrl;
        playlist.CoverUrl = dto.CoverUrl;
        playlist.LogoUrl = dto.LogoUrl;
        if (dto.IsAutomatic.HasValue) playlist.IsAutomatic = dto.IsAutomatic.Value;
        if (dto.Rules is not null || dto.IsAutomatic == false) playlist.RulesJson = playlist.IsAutomatic ? JsonSerializer.Serialize(dto.Rules ?? new PlaylistRulesDto()) : null;
        await context.SaveChangesAsync();
        return CatalogServiceResult<PlaylistDto>.Ok((await GetPlaylistByIdAsync(id, userId))!);
    }

    public async Task<CatalogServiceResult> DeletePlaylistAsync(int id, int userId)
    {
        var playlist = await context.Playlists.FirstOrDefaultAsync(item => item.Id == id && item.UserId == userId);
        if (playlist is null) return CatalogServiceResult.NotFoundResult("Playlist no encontrada.");
        context.Playlists.Remove(playlist);
        await context.SaveChangesAsync();
        await NormalizePlaylistOrdersAsync(userId);
        return CatalogServiceResult.Ok();
    }

    public async Task<CatalogServiceResult> ReorderPlaylistsAsync(ReorderPlaylistsDto dto, int userId)
    {
        if (!HasUniqueIds(dto.OrderedIds)) return CatalogServiceResult.BadRequest("OrderedIds debe contener todas las playlists una sola vez.");
        var playlists = await context.Playlists.Where(item => item.UserId == userId).ToListAsync();
        if (playlists.Count != dto.OrderedIds.Count || playlists.Any(item => !dto.OrderedIds.Contains(item.Id)))
            return CatalogServiceResult.NotFoundResult("Una o más playlists no existen.");
        foreach (var playlist in playlists) playlist.SortOrder = dto.OrderedIds.IndexOf(playlist.Id) + 1;
        await context.SaveChangesAsync();
        return CatalogServiceResult.Ok();
    }

    public async Task<CatalogServiceResult<PlaylistDto>> AddItemAsync(int id, AddPlaylistItemDto dto, int userId)
    {
        var playlist = await context.Playlists.FirstOrDefaultAsync(item => item.Id == id && item.UserId == userId);
        if (playlist is null) return CatalogServiceResult<PlaylistDto>.NotFoundResult("Playlist no encontrada.");
        var game = await context.Games.FirstOrDefaultAsync(item => item.Id == dto.GameId && item.UserId == userId);
        if (game is null) return CatalogServiceResult<PlaylistDto>.NotFoundResult("Juego no encontrado.");
        // Serialize the capacity check with the write, including status changes.
        await using var capacityTransaction = await context.Database.BeginTransactionAsync();
        if (playlist.MaxLength.HasValue)
        {
            int count;
            if (playlist.IsAutomatic)
            {
                var capacityRules = ReadRules(playlist);
                count = await AutomaticQuery(capacityRules, userId).CountAsync();
                if (capacityRules.Limit is > 0) count = Math.Min(count, capacityRules.Limit.Value);
            }
            else count = await context.PlaylistItems.CountAsync(item => item.PlaylistId == id);
            if (count >= playlist.MaxLength.Value)
                return CatalogServiceResult<PlaylistDto>.BadRequest("La playlist ha alcanzado su máximo de juegos.");
        }
        if (playlist.IsAutomatic)
        {
            var rules = ReadRules(playlist);
            var proposedStatus = dto.StatusId ?? game.StatusId;
            if (rules.StatusIds.Count > 0 && !rules.StatusIds.Contains(proposedStatus))
                return CatalogServiceResult<PlaylistDto>.BadRequest("Selecciona un estado admitido por las reglas de esta playlist.");
            if (rules.PlayingNow && !await context.GameStatuses.AnyAsync(status => status.Id == proposedStatus && status.UserId == userId && status.StatusType == SpecialStatusType.Playing))
                return CatalogServiceResult<PlaylistDto>.BadRequest("Selecciona el estado asignado a Jugando ahora.");
            if (dto.StatusId.HasValue && !await context.GameStatuses.AnyAsync(status => status.Id == proposedStatus && status.UserId == userId && status.IsActive))
                return CatalogServiceResult<PlaylistDto>.BadRequest("El estado no está disponible para este usuario.");
            var candidateRules = ReadRules(playlist);
            candidateRules.StatusIds = [];
            candidateRules.PlayingNow = false;
            candidateRules.ExcludedGameIds = [];
            if (!await AutomaticQuery(candidateRules, userId).AnyAsync(candidate => candidate.Id == game.Id))
                return CatalogServiceResult<PlaylistDto>.BadRequest("El juego no cumple las otras reglas de la playlist. Cambiar el estado no basta.");
            if (game.StatusId != proposedStatus)
            {
                var result = await gameService.UpdateGameAsync(game.Id, JsonSerializer.SerializeToElement(new { statusId = proposedStatus }), userId);
                if (!result.Success) return CatalogServiceResult<PlaylistDto>.BadRequest(result.Error ?? "No se pudo cambiar el estado.");
            }
            rules.ExcludedGameIds.Remove(game.Id);
            playlist.RulesJson = JsonSerializer.Serialize(rules);
            playlist.UpdatedAt = DateTime.UtcNow;
            playlist.ModifiedSinceExport = true;
            await context.SaveChangesAsync();
            await capacityTransaction.CommitAsync();
            return CatalogServiceResult<PlaylistDto>.Ok((await GetPlaylistByIdAsync(id, userId))!);
        }
        if (await context.PlaylistItems.AnyAsync(item => item.PlaylistId == id && item.GameId == dto.GameId))
            return CatalogServiceResult<PlaylistDto>.ConflictResult("El juego ya está en esta playlist.");

        var position = await context.PlaylistItems.Where(item => item.PlaylistId == id).MaxAsync(item => (int?)item.Position) ?? -1;
        context.PlaylistItems.Add(new PlaylistItem { PlaylistId = id, GameId = dto.GameId, Position = position + 1 });
        playlist.UpdatedAt = DateTime.UtcNow;
        playlist.ModifiedSinceExport = true;
        await context.SaveChangesAsync();
        await capacityTransaction.CommitAsync();
        return CatalogServiceResult<PlaylistDto>.Ok((await GetPlaylistByIdAsync(id, userId))!);
    }

    private const int MaxGamesPerRequest = 1000;

    /// <summary>Adds the games at the end, in the given order. The ones already in the playlist stay where they are.</summary>
    public async Task<CatalogServiceResult<PlaylistDto>> AddGamesAsync(int id, PlaylistGamesDto dto, int userId)
    {
        if (!HasUniqueIds(dto.GameIds) || dto.GameIds.Count > MaxGamesPerRequest)
            return CatalogServiceResult<PlaylistDto>.BadRequest($"GameIds debe contener entre 1 y {MaxGamesPerRequest} juegos sin repetir.");
        await using var transaction = await context.Database.BeginTransactionAsync();
        var playlist = await context.Playlists.Include(item => item.Items).FirstOrDefaultAsync(item => item.Id == id && item.UserId == userId);
        if (playlist is null) return CatalogServiceResult<PlaylistDto>.NotFoundResult("Playlist no encontrada.");
        if (playlist.IsAutomatic) return CatalogServiceResult<PlaylistDto>.BadRequest("Las playlists automáticas se llenan mediante sus reglas.");
        if (await context.Games.CountAsync(game => game.UserId == userId && dto.GameIds.Contains(game.Id)) != dto.GameIds.Count)
            return CatalogServiceResult<PlaylistDto>.NotFoundResult("Uno o más juegos no existen.");

        var present = playlist.Items.Select(item => item.GameId).ToHashSet();
        var added = dto.GameIds.Where(gameId => !present.Contains(gameId)).ToList();
        if (added.Count > 0)
        {
            if (playlist.Items.Count + added.Count > playlist.MaxLength)
                return CatalogServiceResult<PlaylistDto>.BadRequest("Los juegos no caben en el máximo de la playlist.");
            var position = playlist.Items.Select(item => (int?)item.Position).Max() ?? -1;
            context.PlaylistItems.AddRange(added.Select(gameId => new PlaylistItem { PlaylistId = id, GameId = gameId, Position = ++position }));
            playlist.UpdatedAt = DateTime.UtcNow;
            playlist.ModifiedSinceExport = true;
            await context.SaveChangesAsync();
        }
        await transaction.CommitAsync();
        return CatalogServiceResult<PlaylistDto>.Ok((await GetPlaylistByIdAsync(id, userId))!);
    }

    /// <summary>Takes the games off the playlist; an automatic one excludes them. The games themselves are untouched.</summary>
    public async Task<CatalogServiceResult<PlaylistDto>> RemoveGamesAsync(int id, PlaylistGamesDto dto, int userId)
    {
        if (!HasUniqueIds(dto.GameIds) || dto.GameIds.Count > MaxGamesPerRequest)
            return CatalogServiceResult<PlaylistDto>.BadRequest($"GameIds debe contener entre 1 y {MaxGamesPerRequest} juegos sin repetir.");
        await using var transaction = await context.Database.BeginTransactionAsync();
        var playlist = await context.Playlists.FirstOrDefaultAsync(item => item.Id == id && item.UserId == userId);
        if (playlist is null) return CatalogServiceResult<PlaylistDto>.NotFoundResult("Playlist no encontrada.");
        if (playlist.IsAutomatic)
        {
            var owned = await context.Games.Where(game => game.UserId == userId && dto.GameIds.Contains(game.Id)).Select(game => game.Id).ToListAsync();
            var rules = ReadRules(playlist);
            rules.ExcludedGameIds = rules.ExcludedGameIds.Union(owned).ToList();
            playlist.RulesJson = JsonSerializer.Serialize(rules);
        }
        else
        {
            context.PlaylistItems.RemoveRange(await context.PlaylistItems.Where(item => item.PlaylistId == id && dto.GameIds.Contains(item.GameId)).ToListAsync());
        }
        playlist.UpdatedAt = DateTime.UtcNow;
        playlist.ModifiedSinceExport = true;
        await context.SaveChangesAsync();
        if (!playlist.IsAutomatic) await NormalizeItemPositionsAsync(id);
        await transaction.CommitAsync();
        return CatalogServiceResult<PlaylistDto>.Ok((await GetPlaylistByIdAsync(id, userId))!);
    }

    public async Task<CatalogServiceResult<PlaylistDto>> RemoveItemAsync(int id, int itemId, int userId)
    {
        var automaticPlaylist = await context.Playlists.FirstOrDefaultAsync(playlist => playlist.Id == id && playlist.UserId == userId && playlist.IsAutomatic);
        if (automaticPlaylist is not null)
        {
            if (!await context.Games.AnyAsync(game => game.Id == itemId && game.UserId == userId))
                return CatalogServiceResult<PlaylistDto>.NotFoundResult("Juego no encontrado.");
            var rules = ReadRules(automaticPlaylist);
            if (!rules.ExcludedGameIds.Contains(itemId)) rules.ExcludedGameIds.Add(itemId);
            automaticPlaylist.RulesJson = JsonSerializer.Serialize(rules);
            automaticPlaylist.UpdatedAt = DateTime.UtcNow;
            automaticPlaylist.ModifiedSinceExport = true;
            await context.SaveChangesAsync();
            return CatalogServiceResult<PlaylistDto>.Ok((await GetPlaylistByIdAsync(id, userId))!);
        }
        var item = await context.PlaylistItems
            .Include(candidate => candidate.Playlist)
            .FirstOrDefaultAsync(candidate => candidate.Id == itemId && candidate.PlaylistId == id && candidate.Playlist.UserId == userId);
        if (item is null) return CatalogServiceResult<PlaylistDto>.NotFoundResult("Elemento de playlist no encontrado.");
        if (item.Playlist.IsAutomatic) return CatalogServiceResult<PlaylistDto>.BadRequest("Las playlists automáticas se llenan mediante sus reglas.");
        await using var transaction = await context.Database.BeginTransactionAsync();
        context.PlaylistItems.Remove(item);
        item.Playlist.UpdatedAt = DateTime.UtcNow;
        item.Playlist.ModifiedSinceExport = true;
        await context.SaveChangesAsync();
        await NormalizeItemPositionsAsync(id);
        await transaction.CommitAsync();
        return CatalogServiceResult<PlaylistDto>.Ok((await GetPlaylistByIdAsync(id, userId))!);
    }

    public async Task<CatalogServiceResult> ReorderItemsAsync(int id, ReorderPlaylistItemsDto dto, int userId)
    {
        if (!HasUniqueIds(dto.OrderedIds)) return CatalogServiceResult.BadRequest("OrderedIds debe contener todos los elementos una sola vez.");
        var playlist = await context.Playlists.Include(item => item.Items).FirstOrDefaultAsync(item => item.Id == id && item.UserId == userId);
        if (playlist is null) return CatalogServiceResult.NotFoundResult("Playlist no encontrada.");
        if (playlist.IsAutomatic)
        {
            // Automatic entries are virtual: do not attach them to the tracked
            // collection that SaveChanges would persist as manual items.
            var virtualPlaylist = new Playlist { Id = playlist.Id, IsAutomatic = true, RulesJson = playlist.RulesJson, MaxLength = playlist.MaxLength };
            var members = await RankAutomaticAsync(virtualPlaylist, userId);
            var automaticRules = string.IsNullOrWhiteSpace(playlist.RulesJson)
                ? new PlaylistRulesDto()
                : JsonSerializer.Deserialize<PlaylistRulesDto>(playlist.RulesJson) ?? new PlaylistRulesDto();
            var automaticGameIds = members.Select(game => game.Id).ToHashSet();
            if (dto.OrderedIds.Count != automaticGameIds.Count
                || dto.OrderedIds.Distinct().Count() != dto.OrderedIds.Count
                || dto.OrderedIds.Any(gameId => !automaticGameIds.Contains(gameId)))
            {
                return CatalogServiceResult.BadRequest("OrderedIds debe contener todos los juegos automáticos una sola vez.");
            }

            automaticRules.OrderedGameIds = dto.OrderedIds;
            playlist.RulesJson = JsonSerializer.Serialize(automaticRules);
            playlist.UpdatedAt = DateTime.UtcNow;
            playlist.ModifiedSinceExport = true;
            await context.SaveChangesAsync();
            return CatalogServiceResult.Ok();
        }

        if (!HasUniqueIds(dto.OrderedIds)) return CatalogServiceResult.BadRequest("OrderedIds debe contener todos los elementos una sola vez.");
        if (playlist.Items.Count != dto.OrderedIds.Count || playlist.Items.Any(item => !dto.OrderedIds.Contains(item.Id)))
            return CatalogServiceResult.NotFoundResult("Una o más posiciones no existen.");
        foreach (var item in playlist.Items) item.Position = dto.OrderedIds.IndexOf(item.Id);
        playlist.UpdatedAt = DateTime.UtcNow;
        playlist.ModifiedSinceExport = true;
        await context.SaveChangesAsync();
        return CatalogServiceResult.Ok();
    }

    public async Task<CatalogServiceResult<PlaylistTransferDto>> ExportPlaylistAsync(int id, PlaylistExportReference reference, int userId)
    {
        var playlist = await PlaylistQuery().FirstOrDefaultAsync(item => item.Id == id && item.UserId == userId);
        if (playlist is null) return CatalogServiceResult<PlaylistTransferDto>.NotFoundResult("Playlist no encontrada.");

        await HydrateAutomaticItemsAsync(playlist, userId);

        var transfer = new PlaylistTransferDto
        {
            MaxLength = playlist.MaxLength,
            Name = playlist.Name,
            Description = playlist.Description,
            HeroUrl = playlist.HeroUrl,
            CoverUrl = playlist.CoverUrl,
            LogoUrl = playlist.LogoUrl,
            Games = playlist.Items
                .OrderBy(item => item.Position)
                .ThenBy(item => item.Id)
                .Select(item => reference == PlaylistExportReference.Id
                    ? new PlaylistGameReferenceDto { GameId = item.GameId }
                    : new PlaylistGameReferenceDto { Name = item.Game.Name })
                .ToList()
        };
        return CatalogServiceResult<PlaylistTransferDto>.Ok(transfer);
    }

    public async Task<CatalogServiceResult<PlaylistDto>> ImportPlaylistAsync(PlaylistTransferDto dto, int userId)
    {
        if (dto.MaxLength is <= 0) return CatalogServiceResult<PlaylistDto>.BadRequest("MaxLength debe ser mayor que cero o null.");
        if (dto.MaxLength.HasValue && dto.Games.Count > dto.MaxLength.Value)
            return CatalogServiceResult<PlaylistDto>.BadRequest("El JSON contiene más juegos que el máximo de la playlist.");
        var name = dto.Name.Trim();
        if (!string.Equals(dto.Format, "games-database-playlist", StringComparison.OrdinalIgnoreCase)
            || dto.Version != 1)
        {
            return CatalogServiceResult<PlaylistDto>.BadRequest("El JSON no es una playlist de Games Database compatible.");
        }

        if (name.Length == 0) return CatalogServiceResult<PlaylistDto>.BadRequest("El nombre de la playlist es obligatorio.");
        if (await context.Playlists.AnyAsync(item => item.UserId == userId && item.Name == name))
            return CatalogServiceResult<PlaylistDto>.ConflictResult($"Ya existe una playlist con el nombre '{name}'.");
        if (dto.Games.Count != dto.Games.Count(reference => reference.GameId.HasValue || !string.IsNullOrEmpty(reference.Name)))
            return CatalogServiceResult<PlaylistDto>.BadRequest("Cada juego debe incluir gameId o name.");

        var ids = dto.Games.Where(reference => reference.GameId.HasValue).Select(reference => reference.GameId!.Value).Distinct().ToList();
        var names = dto.Games.Where(reference => !reference.GameId.HasValue && !string.IsNullOrEmpty(reference.Name)).Select(reference => reference.Name!).Distinct().ToList();
        var games = await context.Games
            .Where(game => game.UserId == userId && (ids.Contains(game.Id) || names.Contains(game.Name)))
            .ToListAsync();
        var gamesById = games.ToDictionary(game => game.Id);
        // A shared title is not a unique identifier; explicit owned IDs still work.
        var gamesByName = games.GroupBy(game => game.Name).Where(group => group.Count() == 1).ToDictionary(group => group.Key, group => group.Single());
        var resolvedGames = new List<Game>();
        var missing = new List<string>();
        foreach (var reference in dto.Games)
        {
            Game? game = null;
            if (reference.GameId.HasValue
                && gamesById.TryGetValue(reference.GameId.Value, out var gameById)
                && (string.IsNullOrEmpty(reference.Name) || gameById.Name == reference.Name))
            {
                game = gameById;
            }
            if (game is null && !string.IsNullOrEmpty(reference.Name)) gamesByName.TryGetValue(reference.Name, out game);
            if (game is null)
            {
                missing.Add(reference.GameId.HasValue ? $"gameId {reference.GameId.Value}" : $"name '{reference.Name}'");
                continue;
            }

            if (resolvedGames.Any(item => item.Id == game.Id))
                return CatalogServiceResult<PlaylistDto>.BadRequest($"El juego '{game.Name}' aparece más de una vez en el JSON.");
            resolvedGames.Add(game);
        }

        if (missing.Count > 0)
            return CatalogServiceResult<PlaylistDto>.NotFoundResult($"No se pudieron resolver: {string.Join(", ", missing)}.");

        var maxOrder = await context.Playlists.Where(item => item.UserId == userId).MaxAsync(item => (int?)item.SortOrder) ?? 0;
        var playlist = new Playlist
        {
            UserId = userId,
            Name = name,
            Description = dto.Description,
            MaxLength = dto.MaxLength,
            HeroUrl = dto.HeroUrl,
            CoverUrl = dto.CoverUrl,
            LogoUrl = dto.LogoUrl,
            SortOrder = maxOrder + 1,
            Items = resolvedGames.Select((game, position) => new PlaylistItem { GameId = game.Id, Position = position }).ToList()
        };
        context.Playlists.Add(playlist);
        await context.SaveChangesAsync();
        return CatalogServiceResult<PlaylistDto>.Ok((await GetPlaylistByIdAsync(playlist.Id, userId))!);
    }

    public async Task<CatalogServiceResult<PlaylistPreviewDto>> PreviewAsync(PlaylistPreviewRequest request, int userId)
    {
        if (request.Rules is null || request.PreviewCount is < 1 or > 24 || request.MaxLength is <= 0) return CatalogServiceResult<PlaylistPreviewDto>.BadRequest("Invalid preview limits.");
        if (ValidateRules(request.Rules) is { } error) return CatalogServiceResult<PlaylistPreviewDto>.BadRequest(error);
        var matches = await AutomaticQuery(request.Rules, userId).CountAsync();
        var transient = new Playlist { UserId = userId, IsAutomatic = true, MaxLength = request.MaxLength, RulesJson = JsonSerializer.Serialize(request.Rules) };
        var ranked = await RankAutomaticAsync(transient, userId);
        var games = (await LoadGamesAsync(ranked.Take(request.PreviewCount).Select(game => game.Id), userId)).Select(game => game.ToDto()).ToList();
        await SteamAchievementProgress.FillGamesAsync(context, games, userId);
        return CatalogServiceResult<PlaylistPreviewDto>.Ok(new() { TotalMatches = matches, ReturnedCount = ranked.Count, Games = games });
    }

    public static string? ValidateRules(PlaylistRulesDto rules)
    {
        if (NameSearchMatching.Validate(rules.NameSearch) is { } nameError) return nameError;
        if (rules.UpcomingReleases && ReleaseDateMatching.FindTimeZone(rules.ReleaseTimeZone) is null) return "Upcoming releases require a supported releaseTimeZone.";
        if (rules.GotyYear is < 1900 or > 2100 || rules.PlayedYear is < 1900 or > 2100 || rules.ReleaseYear is < 1900 or > 2100) return "Playlist year must be between 1900 and 2100.";
        if ((rules.GotyYear.HasValue ? 1 : 0) + (rules.PlayedYear.HasValue ? 1 : 0) + (rules.ReleaseYear.HasValue ? 1 : 0) > 1) return "Choose either a GOTY year, a played year or a release year.";
        if (rules.StatusIds is null || rules.PlatformIds is null || rules.PlayedStatusIds is null || rules.OrderedGameIds is null || rules.StatusPriorityIds is null || rules.ExcludedGameIds is null) return "Rule ID lists cannot be null.";
        if (rules.StatusIds.Concat(rules.PlatformIds).Concat(rules.PlayedStatusIds).Concat(rules.OrderedGameIds).Concat(rules.StatusPriorityIds).Concat(rules.ExcludedGameIds).Any(id => id <= 0)) return "Rule IDs must be positive.";
        if (rules.Limit is <= 0 || rules.Search?.Length > 250 || string.IsNullOrWhiteSpace(rules.SortBy)) return "Invalid rule search, sort or limit.";
        if (rules.MinGrade is < 0 or > 100 || rules.MaxGrade is < 0 or > 100 || rules.MinCritic is < 0 or > 100 || rules.MaxCritic is < 0 or > 100 || rules.MinScore is < 0 or > 10 || rules.MaxScore is < 0 or > 10) return "Rule grades or scores are out of range.";
        if (rules.MinGrade > rules.MaxGrade || rules.MinCritic > rules.MaxCritic || rules.MinScore > rules.MaxScore) return "A minimum cannot exceed its maximum.";
        if (JsonSerializer.Serialize(rules).Length > 64_000) return "Rule configuration is too large.";
        return null;
    }

    public async Task<CatalogServiceResult<PagedResult<GameDto>>> GetRulesPageAsync(PlaylistRulesDto rules, int? maxLength, int userId, int page, int pageSize, string? search)
    {
        if (ValidateRules(rules) is { } error) return CatalogServiceResult<PagedResult<GameDto>>.BadRequest(error);
        var transient = new Playlist { UserId = userId, IsAutomatic = true, MaxLength = maxLength, RulesJson = JsonSerializer.Serialize(rules) };
        var phrase = new NameSearchDto { IncludeTerms = string.IsNullOrWhiteSpace(search) ? [] : [search] };
        var candidates = (await RankAutomaticAsync(transient, userId)).Where(game => NameSearchMatching.Matches(game.Name, phrase, ignorePunctuation: true)).ToList();
        page = Math.Clamp(page, 1, 1_000_000); pageSize = Math.Clamp(pageSize, 1, 200);
        var games = (await LoadGamesAsync(candidates.Skip((page - 1) * pageSize).Take(pageSize).Select(game => game.Id), userId)).Select(game => game.ToDto()).ToList();
        await SteamAchievementProgress.FillGamesAsync(context, games, userId);
        return CatalogServiceResult<PagedResult<GameDto>>.Ok(new() { Data = games, TotalCount = candidates.Count, Page = page, PageSize = pageSize });
    }

    // Automatic members are virtual read models, never tracked entity graphs.
    // A later save in the same scope must not attach or persist these members.
    private static IQueryable<Game> WithGameGraph(IQueryable<Game> query) => query
        .Include(game => game.Status)
        .Include(game => game.PlayedStatus)
        .Include(game => game.GamePlayWiths).ThenInclude(mapping => mapping.PlayWith);

    private IQueryable<Playlist> PlaylistQuery() => context.Playlists.AsNoTracking()
        .Include(playlist => playlist.Items).ThenInclude(item => item.Game).ThenInclude(game => game.Status)
        .Include(playlist => playlist.Items).ThenInclude(item => item.Game).ThenInclude(game => game.PlayedStatus)
        .Include(playlist => playlist.Items).ThenInclude(item => item.Game).ThenInclude(game => game.GamePlayWiths).ThenInclude(mapping => mapping.PlayWith);

    private async Task FillSteamAchievementStatsAsync(PlaylistDto playlist, int userId)
    {
        await SteamAchievementProgress.FillGamesAsync(context, playlist.Items.Select(item => item.Game), userId);
    }

    // Only the columns that ordering and summaries read. Automatic lists can match the
    // whole library, so the full game graph is loaded just for the games returned.
    private sealed record RankedGame(int Id, int StatusId, string Name, int? Grade, int? Critic, string? CriticProvider,
        int? Story, decimal? Score, string? Released, DateTime UpdatedAt, string? Hero, string? Cover, string? Logo);

    private async Task HydrateAutomaticItemsAsync(Playlist playlist, int userId)
    {
        if (!playlist.IsAutomatic) return;
        var ranked = await RankAutomaticAsync(playlist, userId);
        var games = await LoadGamesAsync(ranked.Select(game => game.Id), userId);
        playlist.Items = games.Select((game, position) => new PlaylistItem { Id = game.Id, PlaylistId = playlist.Id, GameId = game.Id, Position = position, Game = game, Playlist = playlist }).ToList();
    }

    // Returns the games in the order of the ids; a game deleted in between is skipped.
    private async Task<List<Game>> LoadGamesAsync(IEnumerable<int> orderedIds, int userId)
    {
        var ids = orderedIds.ToList();
        if (ids.Count == 0) return [];
        var games = await WithGameGraph(context.Games.AsNoTracking().Where(game => game.UserId == userId && ids.Contains(game.Id)))
            .ToDictionaryAsync(game => game.Id);
        await context.AttachPlatformsAsync(games.Values);
        return ids.Where(games.ContainsKey).Select(id => games[id]).ToList();
    }

    private async Task<List<RankedGame>> RankAutomaticAsync(Playlist playlist, int userId)
    {
        var rules = ReadRules(playlist);
        var sortBy = rules.SortBy.ToLowerInvariant();
        var viewSort = sortBy switch
        {
            "effectivegrade" when rules.GotyYear.HasValue || rules.PlayedYear.HasValue => SortField.EffectiveGrade,
            "effectiveplayeddate" when rules.PlayedYear.HasValue => SortField.EffectiveFinished,
            _ => (SortField?)null
        };
        var query = AutomaticQuery(rules, userId, viewSort);
        // Ties keep the ID order: every in-memory sort below is stable over this input.
        if (!viewSort.HasValue) query = query.OrderBy(game => game.Id);
        // Owned game IDs are the playlist identity; overlapping or duplicate rows
        // must never produce the same PlaylistItem twice (shared titles stay distinct).
        var games = (await query.Select(game => new RankedGame(game.Id, game.StatusId, game.Name, game.Grade, game.Critic, game.CriticProvider,
            game.Story, game.Score, game.Released, game.UpdatedAt, game.Hero, game.Cover, game.Logo)).ToListAsync()).DistinctBy(game => game.Id).ToList();
        IEnumerable<RankedGame> ordered = viewSort.HasValue ? games : sortBy switch
        {
            "name" => games.OrderBy(game => game.Name),
            "grade" => games.OrderBy(game => game.Grade),
            "critic" => games.OrderBy(game => game.Critic),
            "metacritic" => OrderByProviderRating(games, "Metacritic", rules.SortDescending),
            "steam" => OrderByProviderRating(games, "SteamDB", rules.SortDescending),
            "story" => games.OrderBy(game => game.Story),
            "score" => games.OrderBy(game => game.Score),
            "released" => games.OrderBy(game => game.Released),
            "updated" => games.OrderBy(game => game.UpdatedAt),
            _ => games.OrderBy(game => game.Id)
        };
        if (rules.SortDescending && !viewSort.HasValue && sortBy is not ("metacritic" or "steam")) ordered = ordered.Reverse();
        // Stable ordering retains the configured base sort for newly matching games.
        if (rules.OrderedGameIds.Count > 0)
            ordered = ordered.OrderBy(game => rules.OrderedGameIds.Contains(game.Id) ? rules.OrderedGameIds.IndexOf(game.Id) : int.MaxValue);
        if (rules.GroupByStatus)
        {
            var priorities = rules.StatusPriorityIds.Count > 0 ? rules.StatusPriorityIds : rules.StatusIds;
            ordered = ordered.OrderBy(game => priorities.Contains(game.StatusId) ? priorities.IndexOf(game.StatusId) : int.MaxValue);
        }
        if (rules.Limit is > 0) ordered = ordered.Take(rules.Limit.Value);
        if (playlist.MaxLength is > 0) ordered = ordered.Take(playlist.MaxLength.Value);
        return ordered.ToList();
    }

    // Games carrying the selected rating source are ranked first; games with another
    // source or no score remain in the playlist, after the ranked block by name.
    private static IEnumerable<RankedGame> OrderByProviderRating(IEnumerable<RankedGame> games, string targetProvider, bool descending)
    {
        static string ResolveProvider(RankedGame game) => string.IsNullOrWhiteSpace(game.CriticProvider) ? "Metacritic" : game.CriticProvider.Trim();
        bool IsRanked(RankedGame game) => game.Critic.HasValue && string.Equals(ResolveProvider(game), targetProvider, StringComparison.OrdinalIgnoreCase);
        var ranked = games.Where(IsRanked);
        var orderedRanked = descending
            ? ranked.OrderByDescending(game => game.Critic!.Value)
            : ranked.OrderBy(game => game.Critic!.Value);
        return orderedRanked
            .ThenBy(game => game.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(game => game.Id)
            .Concat(games.Where(game => !IsRanked(game))
                .OrderBy(game => game.Name, StringComparer.OrdinalIgnoreCase)
                .ThenBy(game => game.Id));
    }

    private static PlaylistRulesDto ReadRules(Playlist playlist) => string.IsNullOrWhiteSpace(playlist.RulesJson)
        ? new PlaylistRulesDto()
        : JsonSerializer.Deserialize<PlaylistRulesDto>(playlist.RulesJson) ?? new PlaylistRulesDto();

    private IQueryable<Game> AutomaticQuery(PlaylistRulesDto rules, int userId, SortField? viewSort = null)
    {
        var query = context.Games.AsNoTracking().Where(game => game.UserId == userId);
        if (rules.ExcludedGameIds.Count > 0) query = query.Where(game => !rules.ExcludedGameIds.Contains(game.Id));
        if (rules.NameSearch is not null)
        {
            var json = NameSearchMatching.Serialize(rules.NameSearch);
            query = query.Where(game => NameSearchMatching.SqlMatch(game.Name, json));
        }
        else if (!string.IsNullOrWhiteSpace(rules.Search)) query = query.Where(game => game.Name.Contains(rules.Search));
        if (rules.StatusIds.Count > 0) query = query.Where(game => rules.StatusIds.Contains(game.StatusId));
        if (rules.PlayingNow) query = query.Where(game => game.Status.StatusType == SpecialStatusType.Playing);
        if (rules.PlatformIds.Count > 0) query = query.Where(game => game.PlatformId.HasValue && rules.PlatformIds.Contains(game.PlatformId.Value));
        if (rules.PlayedStatusIds.Count > 0) query = query.Where(game => game.PlayedStatusId.HasValue && rules.PlayedStatusIds.Contains(game.PlayedStatusId.Value));
        if (rules.Favorite.HasValue) query = query.Where(game => game.Favorite == rules.Favorite.Value);
        if (rules.MinGrade.HasValue) query = query.Where(game => game.Grade >= rules.MinGrade.Value);
        if (rules.MaxGrade.HasValue) query = query.Where(game => game.Grade <= rules.MaxGrade.Value);
        if (rules.MinCritic.HasValue) query = query.Where(game => game.Critic >= rules.MinCritic.Value);
        if (rules.MaxCritic.HasValue) query = query.Where(game => game.Critic <= rules.MaxCritic.Value);
        if (rules.MinScore.HasValue) query = query.Where(game => game.Score >= rules.MinScore.Value);
        if (rules.MaxScore.HasValue) query = query.Where(game => game.Score <= rules.MaxScore.Value);
        if (rules.ReleasedFromYear.HasValue) query = query.Where(game => game.Released != null && game.Released.StartsWith(rules.ReleasedFromYear.Value.ToString()));
        if (rules.ReleasedToYear.HasValue) query = query.Where(game => game.Released != null && string.Compare(game.Released, $"{rules.ReleasedToYear.Value + 1}-01-01", StringComparison.Ordinal) < 0);
        if (rules.ReleaseYear is int releaseYear) query = query.Where(game => ReleaseDateMatching.InYear(game.Released, releaseYear));
        if (rules.UpcomingReleases)
        {
            // Capture one local calendar day for this query. The saved rule never
            // freezes a date, and filtering precedes ordering, capacity and paging.
            var zone = ReleaseDateMatching.FindTimeZone(rules.ReleaseTimeZone);
            if (zone is null) return query.Where(game => false);
            var today = ReleaseDateMatching.Today(zone, (timeProvider ?? TimeProvider.System).GetUtcNow());
            query = query.Where(game => ReleaseDateMatching.OnOrAfter(game.Released, today));
        }
        if (rules.HasSteam.HasValue) query = rules.HasSteam.Value ? query.Where(game => game.SteamAppId.HasValue) : query.Where(game => !game.SteamAppId.HasValue);
        if ((rules.GotyYear ?? rules.PlayedYear) is int year)
        {
            query = viewFilters.ApplyFilters(query, YearViewConfiguration(year, rules.GotyYear.HasValue, viewSort, rules.SortDescending), userId);
            // Before the completion filters, while the query is still the ordered one.
            if (viewSort.HasValue) query = ((IOrderedQueryable<Game>)query).ThenBy(game => game.Id);
        }
        return SteamAchievementProgress.ApplyFilters(query, context, userId, rules.FullCompletion, rules.AllAchievements);
    }

    // Match the GOTY and Played in year view templates, including their replay-aware sorting.
    private static ViewConfiguration YearViewConfiguration(int year, bool goty, SortField? primarySort, bool descending)
    {
        var start = $"{year:D4}-01-01";
        var end = $"{year:D4}-12-31";
        ViewFilter DuringYear(FilterField field) => new() { Field = field, Operator = FilterOperator.Between, Value = start, SecondValue = end };
        var configuration = new ViewConfiguration
        {
            FilterGroups =
            [
                new()
                {
                    CombineWith = FilterLogic.Or,
                    Filters =
                    [
                        goty ? new() { Field = FilterField.Started, Operator = FilterOperator.LessThanOrEqual, Value = end } : DuringYear(FilterField.Started),
                        DuringYear(FilterField.Finished),
                        DuringYear(FilterField.ReplayStarted),
                        DuringYear(FilterField.ReplayFinished)
                    ]
                }
            ]
        };
        if (goty)
            configuration.FilterGroups.Insert(0, new() { CombineWith = FilterLogic.Or, Filters = [DuringYear(FilterField.Released), DuringYear(FilterField.ReplayReleased)] });
        if (primarySort is not { } field) return configuration;

        SortField[] fields = goty ? [SortField.EffectiveGrade, SortField.Name]
            : field == SortField.EffectiveGrade
                ? [SortField.EffectiveGrade, SortField.EffectiveFinished, SortField.EffectiveStarted, SortField.Name]
                : [SortField.EffectiveFinished, SortField.EffectiveStarted, SortField.EffectiveGrade, SortField.Name];
        var direction = descending ? SortDirection.Descending : SortDirection.Ascending;
        configuration.Sorting = fields.Select((sortField, index) => new ViewSort
        {
            Field = sortField,
            Order = index + 1,
            Direction = sortField == SortField.Name ? SortDirection.Ascending : direction
        }).ToList();
        return configuration;
    }

    private async Task NormalizePlaylistOrdersAsync(int userId)
    {
        var playlists = await context.Playlists.Where(item => item.UserId == userId).OrderBy(item => item.SortOrder).ThenBy(item => item.Id).ToListAsync();
        for (var index = 0; index < playlists.Count; index++) playlists[index].SortOrder = index + 1;
        await context.SaveChangesAsync();
    }

    private async Task NormalizeItemPositionsAsync(int playlistId)
    {
        var items = await context.PlaylistItems.Where(item => item.PlaylistId == playlistId).OrderBy(item => item.Position).ThenBy(item => item.Id).ToListAsync();
        for (var index = 0; index < items.Count; index++) items[index].Position = index;
        await context.SaveChangesAsync();
    }

    private static bool HasUniqueIds(IReadOnlyCollection<int>? ids) => ids is { Count: > 0 } && ids.Distinct().Count() == ids.Count;
}
