using GamesDatabase.Api.Contracts.Steam;

namespace GamesDatabase.Api.Application.Interfaces;

public interface ISteamSyncService
{
    Task<SteamSyncResult> SyncGameAsync(int userId, int gameId);
    Task<SteamSyncResult> SyncAllUserGamesAsync(int userId, Action<SteamSyncProgress>? onProgress = null, CancellationToken cancellationToken = default);
    Task<SteamImportResult> ImportLibraryAsync(int userId, SteamImportRequest request);
    Task<SteamImportedGameDto> AddStoreGameAsync(int userId, int appId, string? logoUrl = null, string? heroUrl = null, string? coverUrl = null, int? wishlistStatusId = null, string? fallbackName = null);
}
