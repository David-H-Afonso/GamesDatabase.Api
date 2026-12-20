namespace GamesDatabase.Api.Domain.Entities;

/// <summary>Durable, explicitly requested price analysis for a frozen wishlist selection.</summary>
public sealed class SteamWishlistAnalysisJob
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public int UserId { get; set; }
    public int? ActiveUserId { get; set; }
    public Guid ClientRequestId { get; set; }
    public string RequestHash { get; set; } = string.Empty;
    public string Country { get; set; } = "ES";
    public string State { get; set; } = "queued";
    public string ItemsJson { get; set; } = "[]";
    public bool CancelRequested { get; set; }
    public long Revision { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
    public DateTime? FinishedAt { get; set; }
    public DateTime? NextAttemptAt { get; set; }
    public string? LeaseOwner { get; set; }
    public DateTime? LeaseUntil { get; set; }
    public User User { get; set; } = null!;
}
