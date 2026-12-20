namespace GamesDatabase.Api.Domain.Entities;

/// <summary>Immutable price observation for a wishlist item and market.</summary>
public sealed class SteamWishlistPriceSnapshot
{
    public long Id { get; set; }
    public int UserId { get; set; }
    public int SteamAppId { get; set; }
    public string Provider { get; set; } = "steam";
    public string Country { get; set; } = "ES";
    public string Status { get; set; } = "unknown";
    public long? FinalMinor { get; set; }
    public long? InitialMinor { get; set; }
    public string? Currency { get; set; }
    public int? DiscountPercent { get; set; }
    public bool? IsFree { get; set; }
    public string? SourceUrl { get; set; }
    public DateTime CheckedAt { get; set; }
}
