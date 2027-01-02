namespace GamesDatabase.Api.Domain.Entities;

public sealed class CompanionSession
{
    public int UserId { get; set; }
    public User User { get; set; } = null!;
    public Guid SessionId { get; set; }
    public string Source { get; set; } = "";
    public string SourceGameId { get; set; } = "";
    /// <summary>Null when it is not linked, or when its game was deleted.</summary>
    public int? GameId { get; set; }
    public Game? Game { get; set; }
    public string? Name { get; set; }
    public long StartUnixSeconds { get; set; }
    public long? EndUnixSeconds { get; set; }
    public long DurationSeconds { get; set; }
}
