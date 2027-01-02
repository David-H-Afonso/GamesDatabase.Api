using GamesDatabase.Api.Contracts;

namespace GamesDatabase.Api.Application.Interfaces;

/// <summary>One queued lookup, described so its public sources can be read ahead of its turn.</summary>
public sealed record MetadataAutofillUpcoming(Guid JobId, int UserId, int GameId, int Attempts, GameMetadataLookupRequest Request);

public interface IMetadataAutofillJobService
{
    Task QueueQuietAsync(int userId, int gameId, CancellationToken token = default);
    Task<CatalogServiceResult<MetadataAutofillJobDto>> StartAsync(int userId, MetadataAutofillStartRequest request, CancellationToken token = default);
    Task<MetadataAutofillJobDto?> CurrentAsync(int userId, bool includeItems = true, CancellationToken token = default);
    Task<List<MetadataAutofillJobDto>> HistoryAsync(int userId, int skip = 0, int take = 10, CancellationToken token = default);
    Task<MetadataAutofillJobDto?> GetAsync(int userId, Guid jobId, bool includeItems = true, CancellationToken token = default);
    Task<CatalogServiceResult<MetadataAutofillJobDto>> CancelAsync(int userId, Guid jobId, CancellationToken token = default);
    Task<CatalogServiceResult<MetadataAutofillJobDto>> RetryAsync(int userId, Guid jobId, CancellationToken token = default);
    Task<CatalogServiceResult<MetadataAutofillJobDto>> DismissAsync(int userId, Guid jobId, CancellationToken token = default);
    Task<CatalogServiceResult<MetadataAutofillJobDto>> AcceptListedCriticsAsync(int userId, Guid jobId, CancellationToken token = default);
    Task<CatalogServiceResult<GameMetadataApplyDto>> ApplyReviewAsync(int userId, Guid jobId, int gameId, GameMetadataApplyRequest request, CancellationToken token = default);
    /// <summary>Closes a pending review without changing the game.</summary>
    Task<CatalogServiceResult<MetadataAutofillJobDto>> KeepAsync(int userId, Guid jobId, int gameId, CancellationToken token = default);
    /// <summary>The games a worker will process next, starting with the immediate one; null when no batch is due. Reads only.</summary>
    Task<List<MetadataAutofillUpcoming>?> UpcomingAsync(int count, CancellationToken token = default);
    Task<bool> ProcessNextAsync(string workerId, CancellationToken token = default);
}
