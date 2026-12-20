namespace GamesDatabase.Api.Domain.Entities;

/// <summary>Persisted cross-worker Steam Store request throttle.</summary>
public sealed class SteamWishlistAnalysisGate
{
    public int Id { get; set; } = 1;
    public DateTime NextAllowedAt { get; set; }
}
