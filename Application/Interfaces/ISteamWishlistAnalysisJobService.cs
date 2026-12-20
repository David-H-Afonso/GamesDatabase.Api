using GamesDatabase.Api.Contracts.Steam;

namespace GamesDatabase.Api.Application.Interfaces;

public interface ISteamWishlistAnalysisJobService
{
    Task<List<SteamWishlistAnalysisItemDto>> GetObservationsAsync(int userId, string country, CancellationToken token);
    Task<(SteamWishlistAnalysisJobDto? Job, string? Error)> StartAsync(int userId, SteamWishlistAnalysisStartRequest request, CancellationToken token = default);
    Task<SteamWishlistAnalysisJobDto?> GetCurrentAsync(int userId, CancellationToken token = default);
    Task<SteamWishlistAnalysisJobDto?> GetAsync(int userId, Guid jobId, CancellationToken token = default);
    Task<SteamWishlistAnalysisJobDto?> CancelAsync(int userId, Guid jobId, CancellationToken token = default);
    Task<bool> ProcessNextAsync(string workerId, CancellationToken token = default);
}
