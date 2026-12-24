namespace GamesDatabase.Api.Domain.Entities;

/// <summary>One network backup a person asked for. It is never started or retried on its own.</summary>
public class NetworkSyncJob
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public int UserId { get; set; }
    public User User { get; set; } = null!;
    /// <summary>The owner while queued or running; unique, so an account has one active backup.</summary>
    public int? ActiveUserId { get; set; }
    public bool FullSync { get; set; }
    public string State { get; set; } = "queued";
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? StartedAt { get; set; }
    public DateTime? FinishedAt { get; set; }
    public int TotalGames { get; set; }
    public int ProcessedGames { get; set; }
    public string? ResultJson { get; set; }
    public string? Error { get; set; }
}