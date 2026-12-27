namespace GamesDatabase.Api.Domain.Entities;

/// <summary>A user's Steam wishlist entry, kept separate from games they own in GDB.</summary>
public sealed class SteamWishlistItem
{
    public long Id { get; set; }
    public int UserId { get; set; }
    public int SteamAppId { get; set; }
    public string Name { get; set; } = string.Empty;
    public int Position { get; set; }
    public DateTime FirstImportedAt { get; set; }
    public DateTime LastSeenAt { get; set; }
    public DateTime? RemovedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
    /// <summary>Steam's header art. Empty when Steam was asked and has none.</summary>
    public string? HeaderImageUrl { get; set; }
    /// <summary>When the game was found in the user's Steam library or marked as already owned. Steam can keep listing it.</summary>
    public DateTime? OwnedAt { get; set; }
    /// <summary>The recommendation the user chose by hand, with the prices it was chosen at.</summary>
    public string? DecisionJson { get; set; }
    public User User { get; set; } = null!;
}
