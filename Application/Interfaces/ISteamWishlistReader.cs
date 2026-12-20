using GamesDatabase.Api.Contracts.Steam;

namespace GamesDatabase.Api.Application.Interfaces;

public interface ISteamWishlistReader
{
    Task<SteamWishlistReadResult> ReadAsync(string steamId, CancellationToken cancellationToken = default);
}
