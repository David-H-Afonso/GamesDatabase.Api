namespace GamesDatabase.Api.Domain.Entities;

public sealed class CompanionGrant
{
    public Guid Id { get; set; }
    public int UserId { get; set; }
    public User User { get; set; } = null!;
    public string DeviceName { get; set; } = "";
    public string Scopes { get; set; } = "";
    public string RedirectUri { get; set; } = "";
    public string CodeChallenge { get; set; } = "";
    public string CodeHash { get; set; } = "";
    public DateTime CodeExpiresAt { get; set; }
    public DateTime? CodeConsumedAt { get; set; }
    public string? AccessTokenHash { get; set; }
    public DateTime? AccessExpiresAt { get; set; }
    public string? RefreshTokenHash { get; set; }
    public byte[] RenewalKey { get; set; } = [];
    /// <summary>Still accepted: the PC may never have received the answer that replaced it.</summary>
    public string? PreviousRefreshTokenHash { get; set; }
    public DateTime? PreviousRefreshExpiresAt { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? LastUsedAt { get; set; }
    public DateTime? RevokedAt { get; set; }
}
