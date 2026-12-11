using GamesDatabase.Api.Contracts;
using System.Text.Json;

namespace GamesDatabase.Api.Application.Interfaces;

public interface IGameMetadataService
{
    Task<CatalogServiceResult<GameMetadataPreviewDto>> PreviewAsync(int gameId, int userId, GameMetadataLookupRequest request, CancellationToken cancellationToken = default);
    Task<CatalogServiceResult<GameMetadataApplyDto>> ApplyAsync(int gameId, int userId, GameMetadataApplyRequest request, CancellationToken cancellationToken = default);
    Task<CatalogServiceResult<bool>> DismissArtworkAsync(int gameId, int userId, MetadataArtworkPreferenceRequest request, CancellationToken cancellationToken = default);
    Task<bool> ValidateArtworkChoicesAsync(int gameId, int userId, JsonElement gameUpdate, CancellationToken cancellationToken = default);
}
