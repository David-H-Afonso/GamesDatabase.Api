using GamesDatabase.Api.Contracts.Steam;

namespace GamesDatabase.Api.Application.Interfaces;

public interface ISteamWishlistReader
{
    Task<SteamWishlistReadResult> ReadAsync(string steamId, CancellationToken cancellationToken = default);

    /// <summary>Name and header art by AppID. An empty address means that Steam answered and has none; a game without an answer is left out.</summary>
    Task<Dictionary<int, (string? Name, string Header)>> ReadStoreItemsAsync(IReadOnlyCollection<int> appIds, CancellationToken cancellationToken = default);
}
