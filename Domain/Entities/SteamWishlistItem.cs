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
    public User User { get; set; } = null!;
}
