using GamesDatabase.Api.Contracts.Steam;

namespace GamesDatabase.Api.Application.Interfaces;

public interface ISteamApiService
{
    Task<List<SteamOwnedGameDto>> GetOwnedGamesAsync(string steamId);
    /// <summary>Every AppID in the library, free games never played included. Null when Steam does not tell.</summary>
    Task<HashSet<int>?> GetOwnedAppIdsAsync(string steamId, CancellationToken cancellationToken = default) => Task.FromResult<HashSet<int>?>(null);
    Task<SteamPlayerAchievementsResult> GetPlayerAchievementsAsync(string steamId, int appId);
    Task<SteamGameSchemaDto?> GetGameSchemaAsync(int appId);
    Task<SteamAchievementSnapshot> GetAchievementSnapshotAsync(string steamId, int appId);
    Task<SteamPlayerSummaryDto?> GetPlayerSummaryAsync(string steamId);
}
