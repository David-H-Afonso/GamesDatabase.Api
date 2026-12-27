using GamesDatabase.Api.Contracts.Steam;

namespace GamesDatabase.Api.Application.Interfaces;

public interface ISteamReplayService
{
    Task<List<SteamReplayDto>> ListAsync(int userId, CancellationToken cancellationToken = default);

    /// <summary>Asks Steam for every published year and keeps the ones it gives. Null when the user has no linked profile.</summary>
    Task<List<SteamReplayImportResult>?> ImportAsync(int userId, CancellationToken cancellationToken = default);
}
