namespace GamesDatabase.Api.Domain.Entities;

/// <summary>Per-account exclusion for one SteamGridDB asset within a role and edition.</summary>
public sealed class SteamGridDbArtworkDismissal
{
    public int UserId { get; set; }
    public int SteamGridDbId { get; set; }
    public string Role { get; set; } = string.Empty;
    public int AssetId { get; set; }
    public DateTime CreatedAt { get; set; }
}
