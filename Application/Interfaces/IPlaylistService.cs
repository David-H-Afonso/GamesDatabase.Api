using GamesDatabase.Api.Contracts;

namespace GamesDatabase.Api.Application.Interfaces;

public interface IPlaylistService
{
    Task<IEnumerable<PlaylistGroupDto>> GetGroupsAsync(int userId);
    Task<CatalogServiceResult<PlaylistGroupDto>> SaveGroupAsync(int? id, PlaylistGroupSaveDto dto, int userId);
    Task<CatalogServiceResult> DeleteGroupAsync(int id, int userId);
    Task<CatalogServiceResult> ReorderGroupsAsync(ReorderPlaylistsDto dto, int userId);
    Task<CatalogServiceResult> MovePlaylistAsync(int id, PlaylistMoveDto dto, int userId);
    Task<CatalogServiceResult> SetPinnedAsync(int id, bool pinned, int userId);
    Task<CatalogServiceResult> RecordOpenedAsync(int id, int userId);
    Task<IEnumerable<PlaylistSummaryDto>> GetPlaylistsAsync(int userId);
    Task<PlaylistShelvesDto> GetShelvesAsync(int userId, int previewCount);
    /// <summary>The games of a playlist in its order, or null when the user has no such playlist.</summary>
    Task<IReadOnlyList<int>?> GetGameIdsAsync(int id, int userId, CancellationToken cancellationToken = default);
    Task<PlaylistDto?> GetPlaylistByIdAsync(int id, int userId);
    Task<(string Name, int Total, List<GameDto> Games)?> GetHomePreviewAsync(int id, int userId, int previewCount);
    Task<CatalogServiceResult<PlaylistPreviewDto>> PreviewAsync(PlaylistPreviewRequest request, int userId);
    Task<CatalogServiceResult<GamesDatabase.Api.Common.PagedResult<GameDto>>> GetRulesPageAsync(PlaylistRulesDto rules, int? maxLength, int userId, int page, int pageSize, string? search);
    Task<CatalogServiceResult<PlaylistDto>> CreatePlaylistAsync(PlaylistCreateDto dto, int userId);
    Task<CatalogServiceResult<PlaylistDto>> DuplicatePlaylistAsync(int id, PlaylistDuplicateDto dto, int userId);
    Task<CatalogServiceResult<PlaylistDto>> UpdatePlaylistAsync(int id, PlaylistUpdateDto dto, int userId);
    Task<CatalogServiceResult> DeletePlaylistAsync(int id, int userId);
    Task<CatalogServiceResult> ReorderPlaylistsAsync(ReorderPlaylistsDto dto, int userId);
    Task<CatalogServiceResult<PlaylistFitDto>> GetFitAsync(int id, int gameId, int userId);
    Task<CatalogServiceResult<PlaylistDto>> AddItemAsync(int id, AddPlaylistItemDto dto, int userId);
    Task<CatalogServiceResult<PlaylistDto>> AddGamesAsync(int id, PlaylistGamesDto dto, int userId);
    Task<CatalogServiceResult<PlaylistDto>> RemoveGamesAsync(int id, PlaylistGamesDto dto, int userId);
    Task<CatalogServiceResult<PlaylistDto>> RemoveItemAsync(int id, int itemId, int userId);
    Task<CatalogServiceResult> ReorderItemsAsync(int id, ReorderPlaylistItemsDto dto, int userId);
    Task<CatalogServiceResult<PlaylistTransferDto>> ExportPlaylistAsync(int id, PlaylistExportReference reference, int userId);
    Task<CatalogServiceResult<PlaylistDto>> ImportPlaylistAsync(PlaylistTransferDto dto, int userId);
}
